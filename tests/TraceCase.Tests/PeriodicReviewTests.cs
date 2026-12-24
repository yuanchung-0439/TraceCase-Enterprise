using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;
using TraceCase.Core.Notices;

namespace TraceCase.Tests;

public class PeriodicReviewTests(Fixture fixture) : GovernanceTest(fixture)
{
    async Task Remind()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Reviews>().Remind();
    }

    async Task<string> Told(Guid document)
    {
        await using var db = Db();
        var notices = await db.Notices.Where(n => n.DocumentId == document && (n.Kind == NoticeKind.ReviewDue || n.Kind == NoticeKind.ReviewOverdue)).OrderBy(n => n.Id).ToListAsync();
        return string.Join(" ", notices.Select(n => $"{Ids.Single(i => i.Value == n.PersonId).Key}:{n.Kind}"));
    }

    async Task<DateOnly?> Next(Guid document)
    {
        await using var db = Db();
        return await db.Documents.Where(d => d.Id == document).Select(d => d.NextReviewOn).SingleAsync();
    }

    /// <summary>Goes the whole way to being in force today.</summary>
    async Task<Guid> InForce(DocumentType type)
    {
        await Route(type, Step());
        var (document, version) = await Draft(type);
        await Ok(Approve("boss", await Submit("member", version)));
        Assert.Equal(Stage.Effective, (await Version(version)).Stage);
        return document;
    }

    [Fact]
    public async Task The_responsible_person_is_told_once_before_and_once_when_late()
    {
        await Rule(Policy, null, reviewMonths: 12);
        var document = await InForce(Policy);
        Assert.Equal(Today.AddMonths(12), await Next(document));
        await Remind();
        Assert.Equal("", await Told(document));

        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.NextReviewOn, Today.AddDays(30)));
        await Task.WhenAll(Remind(), Remind());
        await Remind();
        Assert.Equal("member:ReviewDue", await Told(document));
        Assert.Equal(document, (await Get(await As("member"), "/api/reviews/due"))[0].GetProperty("id").GetGuid());
        Assert.Equal(0, (await Get(await As("clerk"), "/api/reviews/due")).GetArrayLength());

        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.NextReviewOn, Today));
        await Remind();
        await Remind();
        Assert.Equal("member:ReviewDue member:ReviewOverdue", await Told(document));
    }

    [Fact]
    public async Task Confirming_starts_the_next_period()
    {
        await Rule(Policy, null, reviewMonths: 6);
        var document = await InForce(Policy);
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.NextReviewOn, Today.AddDays(-3)));
        await Remind();
        await Refused(403, "forbidden", TryPost("viewer", $"/api/documents/{document}/review", new { note = "看起來沒問題" }));
        await Refused(422, "bad_text", TryPost("member", $"/api/documents/{document}/review", new { note = " " }));
        await Ok(TryPost("member", $"/api/documents/{document}/review", new { note = "內容仍適用" }));
        Assert.Equal(Today.AddMonths(6), await Next(document));
        Assert.Equal(0, (await Get(await As("member"), "/api/reviews/due")).GetArrayLength());
        // The next period has reminders of its own.
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.NextReviewOn, Today.AddDays(5)));
        await Remind();
        Assert.Equal("member:ReviewOverdue member:ReviewDue", await Told(document));

        await Ok(TryPost("boss", $"/api/documents/{document}/retire", new { reason = "由新制度取代" }));
        Assert.Null(await Next(document));
        await Refused(409, "no_review", TryPost("boss", $"/api/documents/{document}/review", new { note = "x" }));
    }

    [Fact]
    public async Task Changing_the_cycle_changes_open_dates()
    {
        await Rule(Policy, null);
        var (document, _) = await Published(Policy, -100);
        var (retired, _) = await Published(Policy, -100, -10);
        Assert.Null(await Next(document));
        await Rule(Policy, null, reviewMonths: 12);
        Assert.Equal(Today.AddDays(-100).AddMonths(12), await Next(document));
        Assert.Null(await Next(retired));
        await Ok(TryPost("member", $"/api/documents/{document}/review", new { note = "仍適用" }));
        await Rule(Policy, null, reviewMonths: 3);
        Assert.Equal(Today.AddMonths(3), await Next(document));
        await Rule(Policy, null);
        Assert.Null(await Next(document));

        // Another type brings its own cycle.
        await Rule(Notice, null, reviewMonths: 24);
        var boss = await As("boss");
        var now = await Get(boss, $"/api/documents/{document}");
        await Ok(Send(boss, HttpMethod.Patch, $"/api/documents/{document}", new { name = now.GetProperty("name").GetString(), responsibleId = Ids["member"], typeId = Notice.Id }, now.GetProperty("revision").GetUInt32()));
        Assert.Equal(Today.AddMonths(24), await Next(document));
    }

    [Fact]
    public async Task A_person_who_left_does_not_swallow_the_reminder()
    {
        await Rule(Policy, null, reviewMonths: 1);
        var (document, _) = await Published(Policy, -400);
        await Rule(Policy, null, reviewMonths: 12);
        await using (var db = Db()) await db.People.Where(p => p.Id == Ids["member"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, false));
        await Remind();
        Assert.Equal("boss:ReviewOverdue", await Told(document));
        // Nobody above them either: records staff hear about it.
        var (other, _) = await Published(Policy, -400);
        await Rule(Policy, null, reviewMonths: 11);
        await using (var db = Db()) await db.People.Where(p => p.Id == Ids["boss"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, false));
        await Remind();
        Assert.EndsWith("admin:ReviewOverdue", await Told(other));
    }
}
