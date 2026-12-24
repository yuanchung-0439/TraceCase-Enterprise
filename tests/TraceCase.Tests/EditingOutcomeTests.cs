using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Access;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>What becomes of the work once everybody has left the editor.</summary>
public class EditingOutcomeTests(Fixture fixture) : EditingTest(fixture)
{
    async Task Tick()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EditingService>().Tidy();
    }

    /// <summary>Takes the newest version through inspection.</summary>
    async Task Inspect(InspectResult? scan = null)
    {
        await RunInternal();
        await Done(Engine(Main), (await Claim(Engine(Main), "inspect"))!, scan ?? Scan());
        await RunInternal();
    }

    static readonly InspectResult Secret = Scan(Level.L5, "blocked", reason: "secret"), Malware = Scan(Level.L5, "blocked", "infected", "malware");

    async Task<List<Core.Documents.Version>> Versions(Guid id)
    {
        await using var db = Db();
        return await db.Versions.AsNoTracking().Where(v => v.DocumentId == id).OrderBy(v => v.Number).ToListAsync();
    }

    async Task<string> Released(Core.Documents.Version version)
    {
        using var reader = new StreamReader(await Fixture.Objects.Open(version.Zone, version.ObjectKey!));
        return await reader.ReadToEndAsync();
    }

    async Task<string[]> Told(NoticeKind kind)
    {
        await using var db = Db();
        var people = await db.Notices.Where(n => n.Kind == kind).Select(n => n.PersonId).ToListAsync();
        return [.. people.Select(p => Ids.Single(i => i.Value == p).Key).Order()];
    }

    /// <summary>Two people changed it, and the content was refused for a password in it.</summary>
    async Task<(Guid Id, Place Member, Place Boss)> HeldBack()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        await Save(member, "密碼 hunter2");
        await Seen("boss", boss, left: true);
        await Seen("member", member, left: true);
        await Save(member, "密碼 hunter2!", closing: true);
        await Inspect(Secret);
        return (id, member, boss);
    }

    [Fact]
    public async Task Finished_session_becomes_one_inspected_version_with_all_editors()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        await Save(member, "甲");
        await Save(boss, "甲乙");
        await Seen("boss", boss, left: true);
        await Seen("member", member, left: true);
        await Save(member, "甲乙丙", closing: true);
        await Refused(401, "edit_token", Info(member)); // It is over.
        // Both see that it is being checked. The others do not know yet.
        foreach (var who in new[] { "member", "boss" })
        {
            var newest = (await View(who, id)).GetProperty("versions")[0];
            Assert.Equal((2, "Checking"), (newest.GetProperty("number").GetInt32(), newest.GetProperty("safety").GetString()));
            Assert.Equal(["測試 boss", "測試 member"], newest.GetProperty("editors").EnumerateArray().Select(e => e.GetString()).Order());
        }
        Assert.Equal(1, (await View("clerk", id)).GetProperty("versions").GetArrayLength());
        await Inspect();
        var version = (await Versions(id))[^1];
        Assert.Equal((2, Safety.Available, "甲乙丙"), (version.Number, version.Safety, await Released(version)));
        Assert.Equal((EditState.Done, (Guid?)version.Id), ((await Session(member)).State, (await Session(member)).VersionId));
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{member.Session:n}/"));
        Assert.Equal(2, (await View("clerk", id)).GetProperty("currentVersion").GetInt32());
        Assert.NotEqual(member.Session, (await Join("member", id)).Session);
    }

    [Fact]
    public async Task Everyone_who_left_before_the_only_save_is_an_author()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        await Seen("boss", boss, left: true);
        await Seen("member", member, left: true);
        await Save(member, "兩人都寫了", closing: true); // The editor saves once, after the last page has closed.
        Assert.Equal(2, (await View("member", id)).GetProperty("versions")[0].GetProperty("editors").GetArrayLength());
    }

    [Fact]
    public async Task Session_without_changes_makes_no_version()
    {
        Clock.Stop();
        var id = await Office();
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Tick();
        Assert.Equal(EditState.Open, (await Session(at)).State); // The last save may still be on its way.
        Clock.Offset += TimeSpan.FromSeconds(31);
        await Tick();
        Assert.Equal(EditState.Done, (await Session(at)).State);
        Assert.Single(await Versions(id));
        await Ok((await As("boss")).PostAsync($"/api/documents/{id}/checkout", null));
    }

    [Fact]
    public async Task Content_changed_back_makes_no_version()
    {
        var id = await Office();
        var at = await Join("member", id);
        await Save(at, "改了");
        await Seen("member", at, left: true);
        await Save(at, "第一版", closing: true);
        Assert.Equal((EditState.Done, 1), ((await Session(at)).State, (await Versions(id)).Count));
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{at.Session:n}/"));
    }

    [Fact]
    public async Task Someone_who_just_joined_keeps_the_session_open()
    {
        Clock.Stop();
        var id = await Office();
        var member = await Join("member", id);
        Clock.Offset += TimeSpan.FromMinutes(1);
        var boss = await Join("boss", id); // The editor page is still loading.
        await Save(member, "甲", closing: true);
        Assert.Equal(EditState.Open, (await Session(member)).State);
        Assert.Equal("甲", await Text(boss));
    }

    [Fact]
    public async Task Two_servers_finish_a_session_once()
    {
        Clock.Stop();
        var id = await Office();
        var at = await Join("member", id);
        await Save(at, "甲");
        await Seen("member", at, left: true);
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Task.WhenAll(Tick(), Tick(), Tick());
        Assert.Equal(2, (await Versions(id)).Count);
        await using var db = Db();
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.State == JobState.Waiting && j.Kind == JobKind.Finalize));
    }

    [Fact]
    public async Task Abandoned_session_finishes_after_15_minutes_with_the_last_save()
    {
        Clock.Stop();
        var id = await Office();
        var at = await Join("member", id);
        Clock.Offset += TimeSpan.FromMinutes(5);
        await Save(at, "甲");
        Clock.Offset += TimeSpan.FromMinutes(14); // The page went silent long ago, but the editor saved.
        await Tick();
        Assert.Equal(EditState.Open, (await Session(at)).State);
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Tick();
        await Inspect();
        Assert.Equal("甲", await Released((await Versions(id))[^1]));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Late_save_after_finishing_is_not_lost(bool released)
    {
        var id = await Office();
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Save(at, "甲", closing: true);
        if (released) await Inspect();
        await Save(at, "甲 遲到的修改");
        if (!released) await Inspect();
        var version = (await Versions(id))[^1];
        Assert.Equal((2, "甲"), (version.Number, await Released(version))); // What was inspected stays as it was.
        Assert.Equal(EditState.Held, (await Session(at)).State);
        Assert.Equal(["member"], await Told(NoticeKind.EditHeld));
        var again = await Join("member", id);
        Assert.Equal("甲 遲到的修改", await Text(again));
        await Seen("member", again, left: true);
        await Save(again, "甲 遲到的修改。", closing: true);
        await Inspect();
        Assert.Equal((3, "甲 遲到的修改。"), ((await Versions(id))[^1].Number, await Released((await Versions(id))[^1])));
    }

    [Fact]
    public async Task Late_save_is_refused_once_the_document_has_moved_on()
    {
        var id = await Office();
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Save(at, "甲", closing: true);
        await Inspect();
        await Publish("規章.docx", "別人的新版"u8.ToArray(), who: "boss", documentId: id, baseVersion: 2);
        await Refused(401, "edit_token", TrySave(at, "遲到"));
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{at.Session:n}/"));
    }

    [Fact]
    public async Task Blocked_content_is_held_and_can_be_corrected()
    {
        var (id, member, _) = await HeldBack();
        Assert.Equal(["boss", "member"], await Told(NoticeKind.EditHeld));
        var editing = (await View("boss", id)).GetProperty("editing");
        Assert.Equal(("Held", "secret"), (editing.GetProperty("state").GetString(), editing.GetProperty("reason").GetString()));
        Assert.Equal(7, Math.Round((editing.GetProperty("keptUntil").GetDateTimeOffset() - Clock.GetUtcNow()).TotalDays, 2));
        // Others who may edit learn why they cannot, as the refusal below also says, but not what was found.
        var others = (await View("clerk", id)).GetProperty("editing");
        Assert.Equal((false, true, JsonValueKind.Null, editing.GetProperty("keptUntil").GetDateTimeOffset()),
            (others.GetProperty("mine").GetBoolean(), editing.GetProperty("mine").GetBoolean(), others.GetProperty("reason").ValueKind, others.GetProperty("keptUntil").GetDateTimeOffset()));
        // Someone who took no part may not read what nobody has cleared.
        await Refused(409, "edit_held", TryJoin("clerk", id));
        await Refused(409, "edit_held", (await As("clerk")).PostAsync($"/api/documents/{id}/checkout", null));

        var again = await Join("member", id);
        Assert.Equal((member.Session, "密碼 hunter2!"), (again.Session, await Text(again)));
        await Seen("member", again, left: true);
        await Save(again, "沒有密碼", closing: true);
        await Inspect();
        var version = (await Versions(id))[^1];
        Assert.Equal((Safety.Available, "沒有密碼"), (version.Safety, await Released(version)));
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{again.Session:n}/"));
        Assert.Equal(JsonValueKind.Null, (await View("member", id)).GetProperty("editing").ValueKind);
    }

    [Fact]
    public async Task Held_content_opened_without_a_correction_stays_held_until_the_same_day()
    {
        Clock.Stop();
        var (id, _, _) = await HeldBack();
        await using var db = Db();
        var until = (await db.EditSessions.AsNoTracking().SingleAsync()).HeldUntil;
        var again = await Join("member", id);
        await Seen("member", again, left: true);
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Tick();
        var session = await db.EditSessions.AsNoTracking().SingleAsync();
        Assert.Equal((EditState.Held, until, 2), (session.State, session.HeldUntil, (await Versions(id)).Count));
    }

    [Fact]
    public async Task The_home_page_lists_what_a_person_is_working_on()
    {
        async Task<string> Working(string who) => string.Join(" ", (await Get(await As(who), "/api/working")).EnumerateArray().Select(w =>
            $"{w.GetProperty("name").GetString()}:{w.GetProperty("kind").GetString()}:{string.Join("+", w.GetProperty("with").EnumerateArray().Select(n => n.GetString()!.Replace("測試 ", "")))}"));
        var (held, _, _) = await HeldBack();
        var open = await Office("共編.docx");
        var (member, boss) = (await Join("member", open), await Join("boss", open));
        await Ok((await As("member")).PostAsync($"/api/documents/{World.Budget.Id}/checkout", null));
        var name = World.Budget.Name;
        Assert.Equal($"規章.docx:Held: 共編.docx:Editing:boss {name}:CheckedOut:", await Working("member"));
        Assert.Equal("規章.docx:Held: 共編.docx:Editing:member", await Working("boss"));
        Assert.Equal("", await Working("clerk"));
        await Seen("boss", boss, left: true);
        Assert.Equal("規章.docx:Held:", await Working("boss"));
        // Returned, or no longer allowed: nothing is left to go on with.
        await Ok((await As("member")).DeleteAsync($"/api/documents/{World.Budget.Id}/checkout"));
        Assert.Equal("規章.docx:Held: 共編.docx:Editing:", await Working("member"));
        await Remove("member");
        Assert.Equal("", await Working("member"));
    }

    [Theory, InlineData("boss", 204), InlineData("member", 204), InlineData("clerk", 403)]
    public async Task Its_editors_or_a_manager_can_give_up_held_content(string who, int status)
    {
        var (id, member, _) = await HeldBack();
        Assert.Equal(status, (int)(await (await As(who)).DeleteAsync($"/api/documents/{id}/edit")).StatusCode);
        if (status != 204) return;
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{member.Session:n}/"));
        await Ok((await As("clerk")).PostAsync($"/api/documents/{id}/checkout", null));
    }

    [Fact]
    public async Task Draft_can_be_submitted_after_refused_work_on_it_was_given_up()
    {
        var (id, _, _) = await HeldBack();
        await using (var db = Db()) await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Notice.Id));
        Assert.Equal(JsonValueKind.Null, (await View("member", id)).GetProperty("primaryAction").ValueKind);
        await Ok((await As("member")).DeleteAsync($"/api/documents/{id}/edit"));
        Assert.Equal("submit", (await View("member", id)).GetProperty("primaryAction").GetString());
        await Submit("member", (await Versions(id))[0].Id);
    }

    [Fact]
    public async Task Work_under_way_cannot_be_given_up()
    {
        var id = await Office();
        await Join("member", id);
        await Refused(404, "not_found", (await As("boss")).DeleteAsync($"/api/documents/{id}/edit"));
    }

    [Fact]
    public async Task Malware_is_deleted_and_cannot_be_reopened()
    {
        var id = await Office();
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Save(at, "壞東西", closing: true);
        await Inspect(Malware);
        Assert.Equal(EditState.Done, (await Session(at)).State);
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{at.Session:n}/"));
        await Refused(401, "edit_token", TrySave(at, "壞東西又來了"));
        Assert.Equal("第一版", await Text(await Join("member", id)));
    }

    [Fact]
    public async Task Held_content_is_removed_after_7_days_and_its_editors_are_told_before()
    {
        Clock.Stop();
        var (id, member, _) = await HeldBack();
        Clock.Offset += new TimeSpan(5, 23, 59, 0);
        await Tick();
        Assert.Empty(await Told(NoticeKind.EditExpiring));
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Tick();
        await Tick();
        Assert.Equal(["boss", "member"], await Told(NoticeKind.EditExpiring));
        Clock.Offset += TimeSpan.FromDays(1);
        await Tick();
        Assert.Equal(EditState.Done, (await Session(member)).State);
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{member.Session:n}/"));
        SignOutAll();
        await Ok((await As("clerk")).PostAsync($"/api/documents/{id}/checkout", null));
    }

    [Fact]
    public async Task Nobody_clears_a_file_they_helped_to_write()
    {
        await using (var db = Db())
        {
            db.Add(World.Grant(World.FinanceSpace, PrincipalKind.Person, Ids["admin"], SpaceRole.Editor));
            await db.SaveChangesAsync();
        }
        var id = await Office();
        var (member, admin) = (await Join("member", id), await Join("admin", id));
        await Save(member, "甲");
        await Seen("admin", admin, left: true);
        await Seen("member", member, left: true);
        await Save(member, "乙", closing: true);
        await Inspect(Scan(Level.L4, "opaque"));
        var version = (await Versions(id))[^1];
        Assert.Equal(Safety.NeedsReview, version.Safety);
        await Refused(403, "self_review", (await As("admin")).PostAsJsonAsync($"/api/versions/{version.Id}/clearance", new { approve = true, note = "可以" }));
        Assert.True((await Get(await As("admin"), "/api/reviews"))[0].GetProperty("mine").GetBoolean());
        Assert.DoesNotContain(version.Id.ToString(), (await Get(await As("admin"), "/api/inbox")).GetRawText());
    }

    [Fact]
    public async Task Editing_a_controlled_document_makes_a_draft_and_readers_keep_the_effective_version()
    {
        var id = await Office();
        await using (var db = Db())
        {
            await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Notice.Id));
            await db.Versions.Where(v => v.DocumentId == id).ExecuteUpdateAsync(v => v.SetProperty(x => x.Stage, Stage.Effective).SetProperty(x => x.EffectiveOn, Today));
        }
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Save(at, "修訂稿", closing: true);
        await Inspect();
        Assert.Equal(Stage.Draft, (await Versions(id))[^1].Stage);
        Assert.Equal((1, 2), ((await View("viewer", id)).GetProperty("currentVersion").GetInt32(), (await View("boss", id)).GetProperty("currentVersion").GetInt32()));
    }

    [Fact]
    public async Task Higher_level_found_after_editing_suspends_shares_as_an_upload_does()
    {
        var id = await Office();
        await Ok((await As("boss")).PostAsJsonAsync($"/api/documents/{id}/shares", new { kind = "Person", principalId = Ids["hr"], role = "Viewer" }));
        var at = await Join("member", id);
        await Seen("member", at, left: true);
        await Save(at, "薪資", closing: true);
        await Inspect(Scan(Level.L3));
        await Refused(404, "not_found", (await As("hr")).GetAsync($"/api/documents/{id}"));
        await using var db = Db();
        Assert.NotNull((await db.Grants.SingleAsync(g => g.DocumentId == id)).SuspendedAt);
    }
}
