using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TraceCase.Tests;

/// <summary>200,000 documents with five pages each, 200 departments, 1,000 people. Measures the whole request.</summary>
public class SearchSpeedTests(Fixture fixture) : PipelineTest(fixture)
{
    /// <summary>Set to the number of documents to fill in. Too large for every run, so the usual one is a tenth.</summary>
    static readonly int Size = int.Parse(Environment.GetEnvironmentVariable("SEARCH_DOCUMENTS") ?? "20000");

    [Fact]
    public async Task Searching_takes_less_than_500_ms()
    {
        await Sql("""
            insert into departments (id, code, name, parent_id)
              select md5('d' || i)::uuid, 'X' || i, '單位 ' || i, case when i > 20 then md5('d' || (i % 20 + 1))::uuid end from generate_series(1, 200) i;
            insert into spaces (id, kind, name, department_id) select md5('s' || i)::uuid, 0, '單位 ' || i, md5('d' || i)::uuid from generate_series(1, 200) i;
            insert into people (id, login, name, password_temporary, active, duties, updated_at)
              select md5('p' || i)::uuid, 'p' || i, '人員 ' || i, false, true, 0, now() from generate_series(1, 1000) i;
            insert into positions (id, person_id, department_id, is_manager, kind, "from")
              select md5('o' || i)::uuid, md5('p' || i)::uuid, md5('d' || (i % 200 + 1))::uuid, i <= 200, 'Primary', '2020-01-01' from generate_series(1, 1000) i;
            insert into grants (id, space_id, kind, principal_id, role)
              select md5('g' || i || k)::uuid, md5('s' || i)::uuid, k, md5('d' || i)::uuid, k + 1 from generate_series(1, 200) i, generate_series(1, 2) k;
            update people set password_hash = (select password_hash from people where login = 'member') where login in ('p150', 'p999');
            -- One of them may also open 20 more departments.
            insert into grants (id, space_id, kind, principal_id, role) select gen_random_uuid(), md5('s' || i)::uuid, 0, md5('p999')::uuid, 0 from generate_series(21, 40) i;
            """);
        await Sql($"""
            insert into documents (id, space_id, name, responsible_id, level, current_version, created_at, updated_at, type_id)
              select md5('f' || i)::uuid, md5('s' || (i % 200 + 1))::uuid, '專案文件 ' || md5(i::text) || '.docx', md5('p' || (i % 1000 + 1))::uuid, 2, 1, now(), now() - i * interval '1 second',
                case when i % 10 = 0 then '0193f000-0000-7000-8000-000000000001'::uuid end from generate_series(1, {Size}) i;
            insert into versions (id, document_id, number, size, level, safety, stage, effective_on, preview_pages, uploaded_by_id, created_at)
              select md5('v' || i)::uuid, md5('f' || i)::uuid, 1, 1000, 2, 1, case when i % 10 = 0 then 3 else 0 end, case when i % 10 = 0 then date '2024-01-01' end, 5, md5('p' || (i % 1000 + 1))::uuid, now() from generate_series(1, {Size}) i;
            insert into grants (id, space_id, document_id, kind, principal_id, role)
              select md5('h' || i)::uuid, md5('s' || (i % 200 + 1))::uuid, md5('f' || i)::uuid, 0, md5('p' || (i % 1000 + 1))::uuid, 1 from generate_series(1, {Size / 5}) i;
            """);
        // Common and rare pairs of characters in the proportions of real text, over four connections. The index is built afterwards, which is much faster.
        await Sql("drop index ix_passages_terms");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(part => Sql($"""
            insert into passages (version_id, page, terms, text)
              select md5('v' || (n / 5 + 1))::uuid, n % 5 + 1, w || case when n % 7 = 0 then array['採購', '購管', '管理'] else array[]::text[] end || case when n % 10007 = 0 then array['獵鷹'] else array[]::text[] end,
                array_to_string(w, '，') || case when n % 7 = 0 then '採購管理' else '' end || case when n % 10007 = 0 then '獵鷹' else '' end
                  || case when n / 5 % 20 = 0 then repeat('這一段是比較長的內文說明，沒有要找的字。', 140) else '' end
              from generate_series({part}, {Size * 5 - 1}, 4) n, lateral (
                select array_agg(chr(19968 + t / 250) || chr(19968 + t % 250)) w from (select floor(60000 * power(random(), 3))::int t from generate_series(1, 60) g where n is not null) drawn) made
            """)));
        await Sql("create index ix_passages_terms on passages using gin (terms)");
        await Sql("vacuum (analyze, parallel 0)");
        List<object> measured = [];
        foreach (var who in new[] { "p150", "p999" })
        {
            var client = await As(who);
            foreach (var q in new[] { "獵鷹", "採購管理", "一一 採購", "專案文件", "專案文件 一一 採購管理", "zzz" })
            {
                var path = $"/api/search?q={Uri.EscapeDataString(q)}";
                var found = (await Get(client, path)).GetProperty("items").GetArrayLength();
                List<double> times = [];
                for (var i = 0; i < Runs; i++)
                {
                    var clock = Stopwatch.StartNew();
                    Assert.True((await client.GetAsync(path)).IsSuccessStatusCode);
                    times.Add(clock.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                var (median, p95) = (Math.Round(times[Runs / 2]), Math.Round(times[Runs * 95 / 100]));
                measured.Add(new { who, q, found, median, p95 });
            }
        }
        var report = JsonSerializer.Serialize(new { documents = Size, passages = Size * 5, runs = Runs, measured }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (Environment.GetEnvironmentVariable("SEARCH_REPORT") is { } file) await File.WriteAllTextAsync(file, report + "\n");
        TestContext.Current.TestOutputHelper!.WriteLine(report);
        // Beside the other tests the slowest runs say more about the machine than about the search.
        Assert.All(measured, m => Assert.True((double)(Full ? ((dynamic)m).p95 : ((dynamic)m).median) < 500, m.ToString()));
    }

    static bool Full => Size >= 200_000;
    static int Runs => Full ? 100 : 20;
}
