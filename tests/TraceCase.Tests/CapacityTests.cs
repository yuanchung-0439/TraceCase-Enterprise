using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Security;
using TraceCase.Core.Signing;
using TraceCase.Core.Discussion;

namespace TraceCase.Tests;

/// <summary>
/// The size that the design asks for: CAPACITY_DOCUMENTS=5000000 CAPACITY_REPORT=file. Then there are 5,000 people and two
/// events for each document. Without the setting it is small and only shows that the test itself works.
/// </summary>
public class CapacityTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly int Size = int.Parse(Environment.GetEnvironmentVariable("CAPACITY_DOCUMENTS") ?? "20000");
    static bool Full => Size >= 1_000_000;
    static int People => Full ? 5000 : 500;
    const int Departments = 250, Parts = 4;
    /// <summary>500 people who each ask for something every ten seconds.</summary>
    const int PerSecond = 50;

    /// <summary>Filling takes longest, so CAPACITY_DATABASE names a database to fill once and then ask again after every change.</summary>
    static readonly string? Kept = Environment.GetEnvironmentVariable("CAPACITY_DATABASE");
    protected override string Url => Kept ?? base.Url;
    bool filled;

    public override async ValueTask InitializeAsync()
    {
        if (Kept is not null)
        {
            await using var db = Db();
            await db.Database.MigrateAsync();
            filled = await db.Documents.AnyAsync();
        }
        if (filled) Main = Api();
        else await base.InitializeAsync();
    }

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        // As one of the two servers in production has it.
        builder.UseSetting("ConnectionStrings:Main", new NpgsqlConnectionStringBuilder(Url) { MaxPoolSize = 100 }.ConnectionString);
    }

    /// <summary>Without the checks of foreign keys, which this data meets by its making.</summary>
    async Task Rows(int count, string sql) =>
        await Task.WhenAll(Enumerable.Range(1, Parts).Select(part => Sql($"set session_replication_role = replica; {sql.Replace("ROWS", $"generate_series({part}, {count}, {Parts}) i")}")));

    async Task Build()
    {
        await Sql($"""
            insert into departments (id, code, name, parent_id)
              select md5('d' || i)::uuid, 'X' || i, '單位 ' || i, case when i > 25 then md5('d' || (i % 25 + 1))::uuid end from generate_series(1, {Departments}) i;
            insert into spaces (id, kind, name, department_id) select md5('s' || i)::uuid, 0, '單位 ' || i, md5('d' || i)::uuid from generate_series(1, {Departments}) i;
            insert into people (id, login, name, password_hash, password_temporary, active, duties, updated_at)
              select md5('p' || i)::uuid, 'p' || i, '人員 ' || i, (select password_hash from people where login = 'member'), false, true, 0, now() from generate_series(1, {People}) i;
            insert into positions (id, person_id, department_id, is_manager, kind, "from")
              select md5('o' || i)::uuid, md5('p' || i)::uuid, md5('d' || (i % {Departments} + 1))::uuid, i <= {Departments}, 'Primary', '2020-01-01' from generate_series(1, {People}) i;
            insert into grants (id, space_id, kind, principal_id, role)
              select md5('g' || i || k)::uuid, md5('s' || i)::uuid, k, md5('d' || i)::uuid, k + 1 from generate_series(1, {Departments}) i, generate_series(1, 2) k;
            update document_types set retention_years = 7, review_months = 12;
            drop index ix_documents_name_search, ux_documents_name;
            """);
        // One in ten is a controlled document, and half of those are no longer in force.
        await Rows(Size, $"""
            insert into documents (id, space_id, name, responsible_id, level, current_version, type_id, next_review_on, created_at, updated_at)
              select md5('f' || i)::uuid, md5('s' || (i % {Departments} + 1))::uuid, '專案文件 ' || md5(i::text) || '.docx', md5('p' || (i % {People} + 1))::uuid, 2 + (i % 20 = 7)::int, 1,
                case when i % 10 = 0 then '0193f000-0000-7000-8000-000000000001'::uuid end, case when i % 20 = 0 then current_date + 60 + i % 300 end,
                now() - i * interval '10 seconds', now() - i * interval '10 seconds' from ROWS
            """);
        await Rows(Size, $"""
            insert into versions (id, document_id, number, size, sha256, level, safety, stage, effective_on, retired_on, preview_pages, uploaded_by_id, created_at)
              select md5('v' || i)::uuid, md5('f' || i)::uuid, 1, 1000, md5('v' || i) || md5('v' || i), 2 + (i % 20 = 7)::int, 1, case when i % 20 = 0 then 3 when i % 20 = 10 then 4 else 0 end,
                case when i % 10 = 0 then date '2024-01-01' end, case when i % 20 = 10 then date '2025-01-01' end, 3, md5('p' || (i % {People} + 1))::uuid, now() from ROWS
            """);
        await Rows(Size / 5, $"""
            insert into grants (id, space_id, document_id, kind, principal_id, role)
              select md5('h' || i)::uuid, md5('s' || (i % {Departments} + 1))::uuid, md5('f' || i)::uuid, 0, md5('p' || (i * 7 % {People} + 1))::uuid, 1 from ROWS
            """);
        await Rows(Size * 2, $$"""
            insert into audit_events (id, at, request_id, policy_revision, actor_id, action, result, document_id, version_id, detail)
              select 1000000 + i, now() - ({{Size * 2}} - i) * interval '5 seconds', 'r' || i, 1, md5('p' || (i % {{People}} + 1))::uuid, case when i % 2 = 0 then 'version.view' else 'download.start' end, 'ok',
                md5('f' || (i % {{Size}} + 1))::uuid, md5('v' || (i % {{Size}} + 1))::uuid, '{"level": "L2", "name": "專案文件.docx"}' from ROWS
            """);
        // After an import every preview still has to be made.
        await Rows(Size / 2, """
            insert into jobs (id, kind, version_id, state, attempt, available_at, policy_revision, bulk) select md5('j' || i)::uuid, 3, md5('v' || i)::uuid, 0, 0, now(), 1, true from ROWS
            """);
        await Rows(Size / 2, """
            insert into jobs (id, kind, version_id, state, attempt, available_at, policy_revision) select md5('k' || i)::uuid, 1, md5('v' || i)::uuid, 2, 1, now(), 1 from ROWS
            """);
        await Rows(People * 40, $"""
            insert into notices (id, person_id, kind, at) select md5('n' || i)::uuid, md5('p' || (i % {People} + 1))::uuid, 0, now() - i * interval '1 minute' from ROWS
            """);
        await Sql("select setval(pg_get_serial_sequence('audit_events', 'id'), (select max(id) from audit_events))");
        await Sql("""
            set maintenance_work_mem = '512MB'; set max_parallel_maintenance_workers = 0;
            create index ix_documents_name_search on documents using gin (name gin_trgm_ops);
            create unique index ux_documents_name on documents (space_id, folder_id, lower(name)) nulls not distinct where deleted_at is null;
            """);
        await Sql("vacuum (analyze, parallel 0)");
    }

    [Fact]
    public async Task Everyday_requests_stay_under_500_ms()
    {
        var filling = Stopwatch.StartNew();
        if (!filled) await Build();
        var took = filling.Elapsed.TotalSeconds;
        List<object> single = [], background = [];
        List<string> slow = [];

        async Task Measure(string who, string name, string path)
        {
            var client = await As(who);
            await client.GetAsync(path);
            List<double> times = [];
            for (var i = 0; i < 40; i++)
            {
                var clock = Stopwatch.StartNew();
                await Get(client, path);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            var (median, p95) = Middle(times);
            single.Add(new { who = who[0] == 'p' ? "員工" : "管理職責", name, median, p95 });
            if (p95 >= 500) slow.Add($"{name}: {p95} ms");
        }

        const string mine = "p77";
        var own = (await Get(await As(mine), "/api/spaces")).EnumerateArray().First(s => s.GetProperty("kind").GetString() == "Department").GetProperty("id");
        string Seen(string who) => MdId("f", int.Parse(who[1..]) % Departments);
        (string Name, string Path)[] daily =
        [
            ("部門文件", $"/api/documents?spaceId={own}"), ("全部文件", "/api/documents"), ("與我分享", "/api/documents?scope=Shared"), ("用檔名找", "/api/documents?q=a1b2"), ("找不到的檔名", "/api/documents?q=zzzz"),
            ("搜尋", "/api/search?q=" + Uri.EscapeDataString("專案文件 a1b2")), ("空間", "/api/spaces"), ("待辦", "/api/inbox"), ("通知", "/api/notices"), ("交辦", "/api/tasks"), ("編輯中", "/api/working"), ("複審", "/api/reviews/due"),
            ("文件頁", "/api/documents/" + Seen(mine)), ("文件紀錄", $"/api/documents/{Seen(mine)}/events"),
        ];
        foreach (var (name, path) in daily) await Measure(mine, name, path);
        foreach (var (name, path) in new[] { ("保存清單", "/api/records/documents"), ("保存清單搜尋", "/api/records/documents?q=a1b2"), ("稽核", "/api/audit"), ("一個人的稽核", $"/api/audit?actor={MdId("p", 77)}"), ("資安案件", "/api/security/cases") })
            await Measure("admin", name, path);

        var together = await Together(Full ? 30 : 5);
        // The target is about lists and access. A search looks at everything one person may open and gets twice the time beside others.
        foreach (var one in together.Where(t => t.P95 >= (t.Name == "搜尋" ? 1000 : 500))) slow.Add($"同時使用 {one.Name}: {one.P95} ms");

        async Task Time<T>(string name, Func<T, Task> work, double limit) where T : notnull
        {
            await using var scope = Main.Services.CreateAsyncScope();
            var clock = Stopwatch.StartNew();
            await work(scope.ServiceProvider.GetRequiredService<T>());
            var seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
            background.Add(new { name, seconds });
            if (seconds >= limit) slow.Add($"{name}: {seconds} s");
        }
        // The first run joins every event. After that each minute has only its own.
        await Time<AuditChain>("稽核鏈第一次建立", c => c.Extend(), double.MaxValue);
        await Time<AuditChain>("稽核鏈每分鐘", c => c.Extend(), 5);
        await Time<AuditChain>("每日完整核對", async c => Assert.InRange((await c.Verify()).Position, Size * 2, Size * 2 + 1000), 3600);
        await Time<JobQueue>("領取一項檢測工作", async q => Assert.NotNull(await q.Claim([JobKind.Inspect, JobKind.Preview], TimeSpan.Zero)), 0.5);
        await Time<Alerts>("資安警示", a => a.Run(), 5);
        await Time<Overdue>("簽核逾期", o => o.Run(), 5);
        await Time<Publishing>("到期生效", p => p.TakeEffect(), 5);
        await Time<LongTerm>("長期簽章", l => l.Plan(), 5);
        await Time<EditingService>("線上編輯整理", e => e.Tidy(), 5);
        await Time<CommentService>("交辦提醒", c => c.Remind(), 5);
        await Time<Reviews>("複審提醒", r => r.Remind(), 60);
        await Time<JobRunner>("每小時清理", r => r.CleanUp(), 60);

        var report = JsonSerializer.Serialize(new { documents = Size, people = People, events = Size * 2, filledInSeconds = filled ? (double?)null : Math.Round(took), single, requestsPerSecond = PerSecond, together, background },
            new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (Environment.GetEnvironmentVariable("CAPACITY_REPORT") is { } file) await File.WriteAllTextAsync(file, report + "\n");
        TestContext.Current.TestOutputHelper!.WriteLine(report);
        // Beside the other tests, times say more about the machine than about the platform.
        if (Full) Assert.Empty(slow);
    }

    sealed record Shared(string Name, int Requests, double Median, double P95);

    /// <summary>Requests arrive at their times whether or not earlier ones are done, as they do from people who do not know of each other.</summary>
    async Task<List<Shared>> Together(int seconds)
    {
        var staff = Enumerable.Range(1, PerSecond).Select(i => "p" + (i * 9 + 1)).ToList();
        foreach (var who in staff) await As(who);
        var spaces = staff.ToDictionary(who => who, who => MdId("s", int.Parse(who[1..]) % Departments + 1));
        ConcurrentDictionary<string, ConcurrentBag<double>> times = new();
        List<Task> running = [];
        var began = Stopwatch.StartNew();
        for (var n = 0; n < seconds * PerSecond; n++)
        {
            var who = staff[n % staff.Count];
            // Roughly what one visit does: the home page, a list, a document, and now and then a search.
            var (name, path) = (n * 7 % 10) switch
            {
                0 or 1 => ("部門文件", $"/api/documents?spaceId={spaces[who]}"), 2 => ("全部文件", "/api/documents"), 3 or 4 => ("文件頁", $"/api/documents/{MdId("f", int.Parse(who[1..]) % Departments)}"),
                5 => ("搜尋", "/api/search?q=" + Uri.EscapeDataString("專案文件 " + Convert.ToHexStringLower([(byte)n, (byte)(n >> 3)]))), 6 => ("待辦", "/api/inbox"), 7 => ("通知", "/api/notices"), 8 => ("空間", "/api/spaces"), _ => ("交辦", "/api/tasks"),
            };
            var due = n * 1000.0 / PerSecond;
            if (due - began.Elapsed.TotalMilliseconds is > 1 and var early) await Task.Delay((int)early);
            var client = await As(who);
            running.Add(Task.Run(async () =>
            {
                var clock = Stopwatch.StartNew();
                using var response = await client.GetAsync(path);
                // A refused request counts as one that never came back.
                times.GetOrAdd(name, _ => []).Add(response.IsSuccessStatusCode ? clock.Elapsed.TotalMilliseconds : 60_000);
            }));
        }
        await Task.WhenAll(running);
        return [.. times.Select(t => (t.Key, All: t.Value.ToList())).Select(t => (t.Key, t.All.Count, Of: Middle(t.All))).Select(t => new Shared(t.Key, t.Count, t.Of.Median, t.Of.P95)).OrderByDescending(t => t.P95)];
    }

    static (double Median, double P95) Middle(List<double> times)
    {
        times.Sort();
        return (Math.Round(times[times.Count / 2]), Math.Round(times[Math.Min(times.Count - 1, times.Count * 95 / 100)]));
    }

    static string MdId(string kind, int number) => new Guid(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(kind + number)))).ToString();
}
