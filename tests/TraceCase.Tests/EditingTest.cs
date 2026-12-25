using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>A platform with a stand-in for the online editor.</summary>
public abstract class EditingTest(Fixture fixture) : ApprovalTest(fixture)
{
    protected static readonly byte[] First = "第一版"u8.ToArray();
    protected readonly FakeEditor editor = new();
    protected readonly Lines log = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Editing:Url", "http://editor.test:9980");
        builder.UseSetting("Editing:PublicUrl", "https://edit.example.test");
        builder.UseSetting("Editing:WopiUrl", "http://core.test:8082");
        builder.UseSetting("PublicUrl", "https://docs.example.test");
        builder.UseSetting("Logging:LogLevel:Default", "Trace");
        builder.ConfigureTestServices(s =>
        {
            s.AddHttpClient<EditorClient>().ConfigurePrimaryHttpMessageHandler(() => editor);
            s.AddLogging(l => l.ClearProviders().AddProvider(log));
        });
    }

    protected sealed class FakeEditor : HttpMessageHandler
    {
        public bool Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) => Down
            ? throw new HttpRequestException("down")
            : Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""
                    <?xml version="1.0"?><wopi-discovery><net-zone name="external-http"><app name="writer">
                    <action default="true" ext="docx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    <action default="true" ext="xlsx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    <action default="true" ext="pptx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    </app></net-zone></wopi-discovery>
                    """),
            });
    }

    protected sealed record Place(Guid Document, Guid Session, Guid Seat, string Token, string Action, long Ttl);

    protected async Task<HttpResponseMessage> TryJoin(string who, Guid id) => await (await As(who)).PostAsync($"/api/documents/{id}/edit", null);

    protected async Task<Place> Join(string who, Guid id)
    {
        var ticket = await Json(await TryJoin(who, id));
        var action = ticket.GetProperty("action").GetString()!;
        var source = Uri.UnescapeDataString(action.Split("WOPISrc=")[1].Split('&')[0]);
        return new(id, Guid.Parse(source[(source.LastIndexOf('/') + 1)..]), ticket.GetProperty("seat").GetGuid(), ticket.GetProperty("token").GetString()!, action, ticket.GetProperty("tokenTtl").GetInt64());
    }

    protected HttpClient Wopi(string token, string port = "8082")
    {
        var client = Main.CreateClient();
        client.DefaultRequestHeaders.Add("Test-Port", port);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    protected Task<HttpResponseMessage> Info(Place at, string port = "8082") => Wopi(at.Token, port).GetAsync($"/wopi/files/{at.Session}");
    protected Task<HttpResponseMessage> Read(Place at) => Wopi(at.Token).GetAsync($"/wopi/files/{at.Session}/contents");
    protected async Task<string> Text(Place at) => await (await Read(at)).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

    protected Task<HttpResponseMessage> TrySave(Place at, string text, string? known = null, bool changed = true, bool closing = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/wopi/files/{at.Session}/contents") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
        request.Headers.Add("X-WOPI-Override", "PUT");
        request.Headers.Add("X-COOL-WOPI-IsModifiedByUser", changed ? "true" : "false");
        if (closing) request.Headers.Add("X-COOL-WOPI-IsExitSave", "true");
        if (known is not null) request.Headers.Add("X-COOL-WOPI-Timestamp", known);
        return Wopi(at.Token).SendAsync(request);
    }

    protected async Task<string> Save(Place at, string text, string? known = null, bool changed = true, bool closing = false) =>
        (await Json(await TrySave(at, text, known, changed, closing))).GetProperty("LastModifiedTime").GetString()!;

    protected async Task<HttpResponseMessage> TrySeen(string who, Place at, bool left = false) =>
        await (await As(who)).PostAsJsonAsync($"/api/documents/{at.Document}/editors", new { seat = at.Seat, left });
    protected async Task<JsonElement> Seen(string who, Place at, bool left = false) => await Json(await TrySeen(who, at, left));
    protected static string[] Names(JsonElement editors) => [.. editors.EnumerateArray().Select(e => e.GetProperty("name").GetString()!.Replace("測試 ", "")).Order()];

    protected async Task<Guid> Office(string name = "規章.docx", Level level = Level.L2) => (await Publish(name, First, level)).Document;
    protected async Task Remove(string who)
    {
        await using var db = Db();
        await db.Positions.Where(p => p.PersonId == Ids[who]).ExecuteDeleteAsync();
    }
    protected async Task<JsonElement> View(string who, Guid id) => await Get(await As(who), $"/api/documents/{id}");
    protected async Task<EditSession> Session(Place at)
    {
        await using var db = Db();
        return await db.EditSessions.AsNoTracking().SingleAsync(s => s.Id == at.Session);
    }
}
