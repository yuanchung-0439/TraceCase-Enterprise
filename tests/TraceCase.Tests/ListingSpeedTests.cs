using System.Diagnostics;

namespace TraceCase.Tests;

/// <summary>100,000 documents in 200 department spaces, 1,000 people. Measures the whole request.</summary>
public class ListingSpeedTests(Fixture fixture) : PipelineTest(fixture)
{
    [Fact]
    public async Task Listing_and_search_p95_is_under_500_ms()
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
            insert into documents (id, space_id, name, responsible_id, level, current_version, created_at, updated_at)
              select md5('f' || i)::uuid, md5('s' || (i % 200 + 1))::uuid, '專案文件 ' || md5(i::text) || '.docx', md5('p' || (i % 1000 + 1))::uuid, 2, 1, now(), now() - i * interval '1 second'
              from generate_series(1, 100000) i;
            insert into versions (id, document_id, number, size, level, safety, preview_pages, uploaded_by_id, created_at)
              select md5('v' || i)::uuid, md5('f' || i)::uuid, 1, 1000, 2, 1, 0, md5('p' || (i % 1000 + 1))::uuid, now() from generate_series(1, 100000) i;
            insert into grants (id, space_id, document_id, kind, principal_id, role)
              select md5('h' || i)::uuid, md5('s' || (i % 200 + 1))::uuid, md5('f' || i)::uuid, 0, md5('p' || (i % 1000 + 1))::uuid, 1 from generate_series(1, 20000) i;
            update people set password_hash = (select password_hash from people where login = 'member') where login in ('p150', 'p999');
            """);
        await Sql("vacuum analyze");
        foreach (var who in new[] { "p150", "p999" })
        {
            var client = await As(who);
            var own = $"/api/documents?spaceId={(await Get(client, "/api/spaces")).EnumerateArray().First(s => s.GetProperty("kind").GetString() == "Department").GetProperty("id")}";
            foreach (var path in new[] { "/api/documents", own, "/api/documents?scope=Shared", "/api/documents?q=a1b", "/api/documents?q=zzz", own + "&q=ff" })
            {
                await client.GetAsync(path);
                List<double> times = [];
                for (var i = 0; i < 50; i++)
                {
                    var clock = Stopwatch.StartNew();
                    var response = await client.GetAsync(path);
                    times.Add(clock.Elapsed.TotalMilliseconds);
                    Assert.True(response.IsSuccessStatusCode);
                }
                times.Sort();
                TestContext.Current.TestOutputHelper!.WriteLine($"{who} {path}: median {times[24]:0} ms, p95 {times[47]:0} ms");
                Assert.True(times[47] < 500, $"{who} {path}: p95 {times[47]:0} ms");
            }
        }
    }
}
