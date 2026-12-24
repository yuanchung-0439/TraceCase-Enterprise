using Microsoft.EntityFrameworkCore;
using Npgsql;
using TraceCase.Core;
using TraceCase.Core.Audit;
using TraceCase.Core.Jobs;

namespace TraceCase.Tests;

public class AuditTests(Fixture fixture) : ApiTest(fixture)
{
    static AuditLog Log(TraceDb db) => new(db, new RequestInfo { Id = "req-1" }, new Policy { Revision = 7 }, TimeProvider.System);

    [Fact]
    public async Task Audit_rows_cannot_be_changed_or_deleted()
    {
        await using var db = Db();
        Log(db).Append(new(null, "test.write", "ok", Detail: new { note = "差旅" }));
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<PostgresException>(() => Sql("update audit_events set result='x'"));
        await Assert.ThrowsAsync<PostgresException>(() => Sql("delete from audit_events"));
        await Assert.ThrowsAsync<PostgresException>(() => Sql("truncate audit_events"));
        var row = await db.AuditEvents.AsNoTracking().SingleAsync();
        Assert.Equal(("test.write", "ok", "req-1", 7), (row.Action, row.Result, row.RequestId, row.PolicyRevision));
        Assert.Equal("差旅", row.Detail!.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Audit_rolls_back_with_the_business_change()
    {
        await using var db = Db();
        await using (await db.Database.BeginTransactionAsync())
        {
            Log(db).Append(new(null, "test.write", "ok"));
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await db.AuditEvents.CountAsync());
    }
}
