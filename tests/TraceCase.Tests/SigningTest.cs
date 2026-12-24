using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>Cases with a company signature. The test plays the engine, everything else is real.</summary>
public abstract class SigningTest(Fixture fixture) : ApprovalTest(fixture)
{
    protected static readonly byte[] Original = Encoding.UTF8.GetBytes("the uploaded Word file"), Final = Pdfs.Plain("Limit is ten thousand"), Page = "RIFF0000WEBP"u8.ToArray();
    protected Authority authority = new();
    protected TestKeys keys = null!;
    protected TimestampLine line = null!;
    protected ListLine lists = null!;

    protected override void Configure(IWebHostBuilder builder)
    {
        (keys, line, lists) = (new(authority), new(authority), new(authority));
        builder.UseSetting("Signing:RootsPath", authority.Roots).UseSetting("Signing:TimestampUrl", "http://time.test/").UseSetting("Signing:Notice", "測試憑證，不具效力");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<SignatureKeys>(keys);
            s.AddHttpClient<TimestampClient>().ConfigurePrimaryHttpMessageHandler(() => line);
            s.AddHttpClient<RevocationLists>().ConfigurePrimaryHttpMessageHandler(() => lists);
        });
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        await db.DocumentTypes.ExecuteUpdateAsync(t => t.SetProperty(x => x.Signature, SignatureLevel.S2));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        authority.Dispose();
        GC.SuppressFinalize(this);
    }

    protected static Task<HttpResponseMessage> Put(HttpClient engine, JobTicket job, string name, byte[] body, Guid? lease = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/internal/jobs/{job.Id}/output/{name}") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-Lease", (lease ?? job.Lease).ToString());
        return engine.SendAsync(request);
    }

    protected static async Task<byte[]> Fetch(HttpClient engine, JobTicket job, string? url = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url ?? job.Input.Url);
        request.Headers.Add("X-Lease", job.Lease.ToString());
        var response = await engine.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    protected async Task Render(byte[]? final = null, int? changes = null)
    {
        var engine = Engine(Main);
        var job = (await Claim(engine, "render"))!;
        await Ok(Put(engine, job, "rendition.pdf", final ?? Final));
        await Ok(Put(engine, job, "page-1.webp", Page));
        if (changes is not null) await Ok(Put(engine, job, "diff.json", """{"changes":[],"truncated":false}"""u8.ToArray()));
        await Done(engine, job, new RenderResult(1, 0, changes, null));
    }

    protected override Task Prepared() => Render();

    protected async Task<JobTicket> Seal(Func<byte[], SealResult, (byte[], SealResult)>? change = null)
    {
        var engine = Engine(Main);
        var job = (await Claim(engine, "seal"))!;
        var approved = await Fetch(engine, job);
        Assert.Equal(job.Input.Sha256, Convert.ToHexStringLower(SHA256.HashData(approved)));
        var (pdf, place) = Pdfs.Prepare(approved);
        if (change is not null) (pdf, place) = change(pdf, place);
        await Ok(Put(engine, job, "prepared.pdf", pdf));
        await Done(engine, job, place);
        return job;
    }

    protected async Task<byte[]> Verify(bool valid = true)
    {
        var engine = Engine(Main);
        var job = (await Claim(engine, "verify"))!;
        Assert.Equal([File.ReadAllText(authority.Roots)], job.Roots!);
        var signed = await Fetch(engine, job);
        await Done(engine, job, new VerifyResult(valid, true, true, Clock.GetUtcNow(), "示範股份有限公司", true));
        return signed;
    }

    /// <summary>Uploaded, submitted and approved by everyone. The next step belongs to the engine.</summary>
    protected async Task<(Guid Case, Guid Document, Guid Version)> Approved(Level level = Level.L2)
    {
        var (document, version) = await Controlled(level);
        var id = await Submit("member", version);
        await Ok(Approve("boss", id));
        return (id, document, version);
    }

    protected async Task<(Guid Document, Guid Version)> Controlled(Level level = Level.L2)
    {
        var (document, version) = await Publish($"{Guid.NewGuid():n}.docx", Original, level);
        await using var db = Db();
        await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Notice.Id));
        return (document, version);
    }

    protected async Task<Rendition> Rendition(Guid id)
    {
        await using var db = Db();
        return await db.Renditions.AsNoTracking().SingleAsync(r => r.ApprovalId == id);
    }

    protected async Task<string?> Problem(Guid id) => (await Case(id)).Problem;

    protected async Task<int> Told(string who, NoticeKind kind)
    {
        await using var db = Db();
        return await db.Notices.CountAsync(n => n.PersonId == Ids[who] && n.Kind == kind);
    }
}
