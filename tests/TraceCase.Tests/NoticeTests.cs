using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Tests;

public class NoticeTests(Fixture fixture) : ApprovalTest(fixture)
{
    readonly MailServer mail = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Mail:Host", "127.0.0.1");
        builder.UseSetting("Mail:Port", mail.Port.ToString());
        builder.UseSetting("Mail:Tls", "false");
        builder.UseSetting("Mail:From", "tracecase@company.test");
        builder.UseSetting("PublicUrl", "https://docs.company.test");
    }

    public override async ValueTask DisposeAsync()
    {
        mail.Dispose();
        await base.DisposeAsync();
    }

    async Task<string> Kinds(string who)
    {
        await using var db = Db();
        return string.Join(",", (await db.Notices.Where(n => n.PersonId == Ids[who]).OrderBy(n => n.Id).ToListAsync()).Select(n => n.Kind));
    }

    async Task<int> Times(string who) => (await Kinds(who)).Split(',').Count(k => k == "Overdue");

    async Task Sweep(WebApplicationFactory<Program>? api = null)
    {
        await using var scope = (api ?? Main).Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Overdue>().Run();
    }

    async Task Post(WebApplicationFactory<Program>? api = null)
    {
        await using var scope = (api ?? Main).Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MailOutbox>().Run();
    }

    Task Email(string who, string mode = "0") => Sql($"update people set email = login || '@company.test', mail_mode = {mode} where login = '{who}'");

    [Fact]
    public async Task Each_step_tells_the_right_people()
    {
        await Delegate("boss", "hrboss");
        var id = await Submit("member", (await Draft(Policy)).Version);
        Assert.Equal(("YourTurn", "YourTurn", ""), (await Kinds("boss"), await Kinds("hrboss"), await Kinds("admin")));
        await Ok(Approve("boss", id));
        Assert.Equal("YourTurn", await Kinds("admin"));
        await Ok(Act("admin", id, "return", new { toStep = 1, comment = "x" }));
        Assert.Equal("YourTurn,YourTurn", await Kinds("boss"));
        await Ok(Act("boss", id, "transfer", new { personId = Ids["hr"], comment = "x" }));
        Assert.Equal("YourTurn", await Kinds("hr"));
        await Ok(Act("hr", id, "return", new { comment = "x" }));
        Assert.Equal("Returned", await Kinds("member"));
        await Ok(Approve("boss", await Submit("member", (await Draft(Notice)).Version)));
        Assert.Equal("Returned,Finished", await Kinds("member"));
    }

    [Fact]
    public async Task Notices_show_the_case_and_can_be_marked_as_read()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        var boss = await As("boss");
        var page = await Get(boss, "/api/notices");
        var item = page.GetProperty("items")[0];
        Assert.Equal((1, "YourTurn", id, false), (page.GetProperty("unread").GetInt32(), item.GetProperty("kind").GetString(), item.GetProperty("approvalId").GetGuid(), item.GetProperty("read").GetBoolean()));
        Assert.EndsWith(".docx", item.GetProperty("documentName").GetString());
        // Someone else's id changes nothing.
        await Ok((await As("hr")).PostAsJsonAsync("/api/notices/read", new { ids = new[] { item.GetProperty("id").GetGuid() } }));
        Assert.Equal(1, (await Get(boss, "/api/notices")).GetProperty("unread").GetInt32());
        await Ok(boss.PostAsJsonAsync("/api/notices/read", new { ids = new[] { item.GetProperty("id").GetGuid() } }));
        Assert.Equal(0, (await Get(boss, "/api/notices")).GetProperty("unread").GetInt32());
    }

    /// <summary>Reads the event stream of one signed-in person.</summary>
    static async Task<StreamReader> Listen(HttpClient client, CancellationToken stop)
    {
        var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, stop);
        Assert.Equal(("text/event-stream", "no"), (response.Content.Headers.ContentType?.MediaType, response.Headers.GetValues("X-Accel-Buffering").Single()));
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop));
        Assert.Equal("change", await Next(reader, stop)); // Sent on connecting, so a reconnected page always reloads.
        return reader;
    }

    static async Task<string> Next(StreamReader reader, CancellationToken stop)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(stop) ?? throw new EndOfStreamException();
            if (line.StartsWith("data:")) return line[5..].Trim();
            Assert.DoesNotContain("docx", line);
        }
    }

    [Fact]
    public async Task Notice_reaches_a_browser_on_the_other_api()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var reader = await Listen(await SignedIn(Api(), "boss"), stop.Token);
        var next = Next(reader, stop.Token);
        await Submit("member", (await Draft(Notice)).Version);
        var time = Stopwatch.StartNew(); // The steps before the notice take their own time on a busy machine.
        Assert.Equal("change", await next);
        Assert.InRange(time.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Notice_is_not_sent_when_the_change_rolls_back()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var next = Next(await Listen(await SignedIn(Api(), "boss"), stop.Token), stop.Token);
        await using (var db = Db())
        {
            await using var tx = await db.Database.BeginTransactionAsync(stop.Token);
            db.Add(new Notice { PersonId = Ids["boss"], Kind = NoticeKind.YourTurn, At = Clock.GetUtcNow() });
            await db.SaveChangesAsync(stop.Token);
        }
        await Task.Delay(700, stop.Token);
        Assert.False(next.IsCompleted);
        Assert.Empty(await Kinds("boss"));
    }

    [Fact]
    public async Task An_open_page_does_not_keep_an_idle_session_alive()
    {
        var boss = await As("boss");
        for (var i = 0; i < 4; i++)
        {
            Clock.Offset += TimeSpan.FromMinutes(9);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (i < 3) await Listen(boss, stop.Token);
            else Assert.Equal(HttpStatusCode.Unauthorized, (await boss.GetAsync("/api/events", stop.Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Overdue_reminds_once_then_escalates_once()
    {
        // Tuesday 09:00 in Taipei. Two working days later is Thursday 18:00.
        Clock.Offset = new DateTimeOffset(2027, 3, 23, 9, 0, 0, TimeSpan.FromHours(8)) - DateTimeOffset.UtcNow;
        await using (var db = Db())
        {
            var top = new Core.Directory.Department { Code = "TOP", Name = "總經理室" };
            db.AddRange(top, World.Seat(Ids["hrboss"], top, manager: true));
            await db.SaveChangesAsync();
            await db.Departments.Where(d => d.Id == World.Finance.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ParentId, top.Id));
        }
        await Submit("member", (await Draft(Notice)).Version);
        async Task<(int, int, int)> At(int day, int hour)
        {
            Clock.Offset += new DateTimeOffset(2027, 3, day, hour, 0, 0, TimeSpan.FromHours(8)) - Clock.GetUtcNow();
            var other = Api();
            await Task.WhenAll(Sweep(), Sweep(other), Sweep(), Sweep(other));
            return (await Times("boss"), await Times("hrboss"), await Times("admin"));
        }
        Assert.Equal((0, 0, 0), await At(25, 17));
        Assert.Equal((1, 0, 0), await At(25, 19));
        Assert.Equal((1, 0, 0), await At(26, 17));
        Assert.Equal((1, 1, 1), await At(26, 19)); // One working day later: the manager above and records staff.
        Assert.Equal((1, 1, 1), await At(29, 19));
    }

    [Fact]
    public async Task Disabled_signer_raises_a_stuck_notice()
    {
        await SecondManager();
        var any = await Submit("member", (await Draft(Notice)).Version);
        await Sweep();
        Assert.Empty(await Kinds("admin"));
        await Sql($"update people set active = false where id = '{Ids["boss"]}'");
        await Sweep();
        Assert.Empty(await Kinds("admin")); // The other manager can still approve.
        await Sql($"update people set active = false where id = '{Ids["hr"]}'");
        await Sweep();
        await Sweep();
        Assert.Equal("Stuck", await Kinds("admin"));
        // Repaired, then stuck again: worth a second notice.
        await Ok((await As("admin")).PostAsJsonAsync($"/api/admin/seats/{(await Case(any)).Steps.Single().Seats[0].Id}/reassign", new { personId = Ids["hrboss"], note = "x" }));
        await Sql($"update people set active = false where id = '{Ids["hrboss"]}'");
        await Sweep();
        Assert.Equal("Stuck,Stuck", await Kinds("admin"));
    }

    [Fact]
    public async Task Mail_contains_no_names_or_reasons()
    {
        await Email("boss");
        var draft = await Draft(Notice);
        var id = await Submit("member", draft.Version);
        await Post();
        await Post();
        var text = Assert.Single(mail.Received);
        Assert.Contains($"https://docs.company.test/approvals/{id}", text);
        Assert.Contains("RCPT TO:<boss@company.test>", text);
        Assert.Matches("20\\d\\d-\\d{6}", text);
        var name = (await Version(draft.Version)).Document.Name;
        foreach (var secret in new[] { name, name[..^5], "年度修訂", "財務部", "測試", "member" }) Assert.DoesNotContain(secret, text);
    }

    [Fact]
    public async Task Mail_retries_and_does_not_block_approvals()
    {
        await Email("boss");
        mail.Fail = true;
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Post();
        Assert.Empty(mail.Received);
        await Ok(Approve("boss", id));
        mail.Fail = false;
        Clock.Offset += TimeSpan.FromMinutes(11);
        await Post();
        Assert.Single(mail.Received);
    }

    [Fact]
    public async Task One_refused_address_does_not_stop_the_others()
    {
        await Email("boss");
        await Email("admin");
        await Route(Notice, Step());
        await Submit("member", (await Draft(Notice)).Version);
        await Ok(Approve("boss", await Submit("member", (await Draft(Policy)).Version)));
        mail.Refuse = "boss@";
        await Post();
        Assert.Contains("admin@company.test", Assert.Single(mail.Received));
    }

    [Fact]
    public async Task Daily_mode_sends_one_message()
    {
        Clock.Offset = new DateTimeOffset(2027, 3, 23, 9, 0, 0, TimeSpan.FromHours(8)) - DateTimeOffset.UtcNow;
        await Email("boss", "1");
        for (var i = 0; i < 3; i++) await Submit("member", (await Draft(Notice)).Version);
        await Post();
        Assert.Empty(mail.Received);
        Clock.Offset += TimeSpan.FromHours(23); // 08:00 the next day.
        await Post();
        await Post();
        Assert.Equal(3, Assert.Single(mail.Received).Split("/approvals/").Length - 1);
    }

    [Fact]
    public async Task Nothing_is_mailed_without_consent_an_address_or_after_reading()
    {
        await Email("boss", "2");
        await Submit("member", (await Draft(Notice)).Version);
        await Post();
        await Sql("update people set mail_mode = 0, email = null");
        await Post();
        await Email("boss");
        await Sql("update notices set read_at = now()");
        await Post();
        Assert.Empty(mail.Received);
    }

    [Fact]
    public async Task Two_apis_never_send_the_same_mail_twice()
    {
        await Email("boss");
        for (var i = 0; i < 5; i++) await Submit("member", (await Draft(Notice)).Version);
        var other = Api();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Post(i % 2 == 0 ? Main : other)));
        Assert.Equal(5, mail.Received.Sum(m => m.Split("/approvals/").Length - 1));
    }

    async Task Change(string who, object change)
    {
        var admin = await As("admin");
        var row = (await Get(admin, $"/api/admin/people?q={who}")).GetProperty("items").EnumerateArray().Single(p => p.GetProperty("login").GetString() == who);
        await Ok(Send(admin, HttpMethod.Patch, $"/api/admin/people/{Ids[who]}", change, row.GetProperty("revision").GetUInt32()));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("subject")]
    public async Task Someone_learns_that_their_sign_in_was_changed_even_when_another_person_uses_it_first(string what)
    {
        await Email("boss", "2"); // Wants no mail.
        await Change("boss", what == "password" ? new { password = "a new temporary one" } : new { issuer = "https://login.company.test", subject = "someone-else" });
        Assert.Equal("SignInChanged", await Kinds("boss"));
        await Sql("update notices set read_at = now()");
        await Post();
        await Post();
        Assert.Contains("RCPT TO:<boss@company.test>", Assert.Single(mail.Received));
    }

    [Fact]
    public async Task Security_and_audit_watch_the_accounts_that_decide()
    {
        Ids["guard"] = (await Person("guard", Duty.Security)).Id;
        Ids["auditor"] = (await Person("auditor", Duty.Audit)).Id;
        await Change("hr", new { name = "人資" });
        await Change("hr", new { password = "a new temporary one" });
        Assert.Equal("", await Kinds("guard")); // An ordinary account.
        async Task Agree()
        {
            var id = (await Get(await As("auditor"), "/api/admin/account-changes"))[0].GetProperty("id").GetGuid();
            await Ok((await As("auditor")).PostAsJsonAsync($"/api/admin/account-changes/{id}/decide", new { approve = true, note = "ok" }));
        }
        await Change("hr", new { duties = new[] { "Audit" } });
        Assert.Equal(("AccountProposed", "AccountProposed", "SignInChanged", ""), (await Kinds("guard"), await Kinds("auditor"), await Kinds("hr"), await Kinds("admin")));
        await Agree();
        await Change("hr", new { duties = new[] { "Audit" } }); // Nothing new.
        await Sql("delete from notices");
        await Change("hr", new { password = "yet another temporary one" });
        Assert.Equal(("AccountProposed", "AccountProposed"), (await Kinds("guard"), await Kinds("hr"))); // Its owner hears of it before it counts.
        await Sql("delete from notices");
        await Agree();
        Assert.Equal(("DutiesChanged", "SignInChanged", ""), (await Kinds("guard"), await Kinds("hr"), await Kinds("auditor")));
        await Sql("delete from notices");
        await Change("hr", new { duties = Array.Empty<string>() });
        Assert.Equal(("DutiesChanged", "DutiesChanged"), (await Kinds("guard"), await Kinds("auditor")));
    }

    [Fact]
    public async Task People_choose_how_they_get_mail_and_administrators_set_the_address()
    {
        var admin = await As("admin");
        async Task<JsonElement> Row() => (await Get(admin, "/api/admin/people?q=boss")).GetProperty("items").EnumerateArray().First(p => p.GetProperty("login").GetString() == "boss");
        async Task<HttpResponseMessage> Set(string email) => await Send(admin, HttpMethod.Patch, $"/api/admin/people/{Ids["boss"]}", new { email }, (await Row()).GetProperty("revision").GetUInt32());
        await Refused(422, "bad_email", Set("not an address"));
        await Refused(422, "bad_email", Set("a@b.test\r\nBcc: x@y.test"));
        await Ok(Set("boss@company.test"));
        Assert.Equal("boss@company.test", (await Row()).GetProperty("email").GetString());
        var boss = await As("boss");
        await Ok(boss.PutAsJsonAsync("/api/me/mail", new { mode = "Daily" }));
        var me = await Get(boss, "/api/me");
        Assert.Equal(("boss@company.test", "Daily"), (me.GetProperty("email").GetString(), me.GetProperty("mailMode").GetString()));
        Assert.Equal("Asia/Taipei", me.GetProperty("timeZone").GetString());
        await Ok(Set(""));
        Assert.Equal(JsonValueKind.Null, (await Row()).GetProperty("email").ValueKind);
    }
}

/// <summary>Speaks just enough SMTP to accept a message. Received holds the envelope and the decoded body.</summary>
sealed class MailServer : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly List<string> received = [];
    public bool Fail { get; set; }
    public string? Refuse { get; set; }
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public IReadOnlyList<string> Received { get { lock (received) return [.. received]; } }

    public MailServer()
    {
        listener.Start();
        _ = Task.Run(async () => { while (true) _ = Serve(await listener.AcceptTcpClientAsync()); });
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        if (Fail) return;
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
        await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test");
        var envelope = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            if (verb == "DATA")
            {
                await writer.WriteLineAsync("354 go");
                var raw = new StringBuilder();
                while (await reader.ReadLineAsync() is { } text && text != ".") raw.AppendLine(text);
                var message = await MimeKit.MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(raw.ToString())));
                lock (received) received.Add($"{envelope}\n{message.Subject}\n{message.TextBody}");
                envelope.Clear();
                await writer.WriteLineAsync("250 ok");
            }
            else if (verb == "RCPT" && Refuse is { } refuse && line.Contains(refuse)) await writer.WriteLineAsync("550 no such person");
            else if (verb == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
            else
            {
                if (verb is "RCPT") envelope.AppendLine(line);
                await writer.WriteLineAsync(verb == "EHLO" ? "250 test" : "250 ok");
            }
        }
    }

    public void Dispose() => listener.Dispose();
}
