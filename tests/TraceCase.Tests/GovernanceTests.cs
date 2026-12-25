using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;

namespace TraceCase.Tests;

public class GovernanceTests(Fixture fixture) : GovernanceTest(fixture)
{
    [Fact]
    public async Task Held_document_cannot_be_deleted_by_the_app_or_by_sql()
    {
        var (document, version) = await Draft(Notice);
        await Hold(document);
        await Refused(409, "legal_hold", Delete("boss", document));
        foreach (var sql in new[]
        {
            $"update documents set deleted_at = now() where id = '{document}'", $"update documents set destroyed_at = now() where id = '{document}'",
            $"delete from versions where id = '{version}'", $"update versions set object_key = null, sha256 = null where id = '{version}'",
            $"delete from held_documents where document_id = '{document}'", "delete from legal_holds",
        })
            Assert.Contains("legal hold", (await Assert.ThrowsAsync<PostgresException>(() => Sql(sql))).MessageText);
        Assert.Equal(HttpStatusCode.OK, (await (await As("member")).GetAsync($"/api/documents/{document}")).StatusCode);
    }

    [Fact]
    public async Task A_held_document_keeps_its_type_but_can_still_be_worked_on()
    {
        var (document, _) = await Draft(Notice);
        await Hold(document);
        var boss = await As("boss");
        var now = await Get(boss, $"/api/documents/{document}");
        Assert.True(now.GetProperty("held").GetBoolean());
        await Refused(409, "legal_hold", Send(boss, HttpMethod.Patch, $"/api/documents/{document}",
            new { name = now.GetProperty("name").GetString(), responsibleId = Ids["member"], typeId = Policy.Id }, now.GetProperty("revision").GetUInt32()));
        await Ok(TryPost("member", $"/api/documents/{document}/checkout"));
    }

    [Fact]
    public async Task A_released_hold_frees_it_unless_another_holds_it()
    {
        var (document, _) = await Draft(Notice);
        var (first, second) = (await Hold(document), await Hold(document));
        await Refused(422, "bad_text", TryPost("admin", $"/api/records/holds/{first}/release", new { note = " " }));
        await Ok(TryPost("admin", $"/api/records/holds/{first}/release", new { note = "已和解" }));
        await Refused(409, "legal_hold", Delete("boss", document));
        await Ok(TryPost("admin", $"/api/records/holds/{second}/release", new { note = "判決確定" }));
        await Refused(409, "hold_released", TryPost("admin", $"/api/records/holds/{second}/documents", new { documentIds = new[] { document } }));
        await Ok(Delete("boss", document));
    }

    [Fact]
    public async Task Only_records_staff_hold_and_they_never_get_content()
    {
        var (document, version) = await Draft(Notice);
        await Refused(403, "duty_required", TryPost("boss", "/api/records/holds", new { name = "x", reason = "y" }));
        await Refused(403, "duty_required", (await As("boss")).GetAsync("/api/records/documents"));
        var admin = await As("admin");
        var name = (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("name").GetString()!;
        var found = (await Get(admin, $"/api/records/documents?q={name[..12]}")).GetProperty("items").EnumerateArray().Single();
        Assert.Equal((document, "財務部", "公告"), (found.GetProperty("id").GetGuid(), found.GetProperty("spaceName").GetString(), found.GetProperty("type").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/documents/{document}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/versions/{version}/pages/1")).StatusCode);
    }

    [Fact]
    public async Task A_document_under_a_retention_rule_cannot_go_to_the_bin()
    {
        await Rule(Policy, 5);
        var (document, _) = await Published(Policy);
        await Refused(409, "retained", Delete("boss", document));
        var (draft, _) = await Draft(Policy);
        await Ok(Delete("boss", draft)); // Never in force, so nothing has to be kept.
    }

    [Fact]
    public async Task A_document_in_force_is_retired_by_a_manager_and_never_just_deleted()
    {
        var (document, _) = await Published(Policy); // The type has no period yet.
        await Refused(403, "forbidden", TryPost("member", $"/api/documents/{document}/retire", new { reason = "x" }));
        foreach (var who in new[] { "member", "boss" }) await Refused(409, "in_force", Delete(who, document));
        await Ok(TryPost("boss", $"/api/documents/{document}/retire", new { reason = "不再使用" }));
        await Ok(Delete("member", document));
    }

    [Fact]
    public async Task The_time_can_be_corrected_until_a_document_was_in_force_and_only_extended_after_that()
    {
        async Task<HttpResponseMessage> To(int? years) => await Send(await As("admin"), HttpMethod.Patch, $"/api/admin/document-types/{Policy.Id}",
            new { name = Policy.Name, signature = "S1", active = true, retentionYears = years, retentionFrom = "Retired" });
        await Draft(Policy);
        await Ok(To(100));
        await Ok(To(10));
        await Published(Policy, -900, -800);
        await Refused(409, "retention_shorter", To(1));
        await Refused(409, "retention_shorter", To(null)); // Or two steps would do what one may not.
        await Ok(To(12));
    }

    [Fact]
    public async Task Another_type_must_not_shorten_the_time()
    {
        await Rule(Policy, 5);
        await Rule(Notice, 1);
        var (document, _) = await Published(Policy);
        var boss = await As("boss");
        var now = await Get(boss, $"/api/documents/{document}");
        Task<HttpResponseMessage> To(Guid? type) => Send(boss, HttpMethod.Patch, $"/api/documents/{document}",
            new { name = now.GetProperty("name").GetString(), responsibleId = Ids["member"], typeId = type }, now.GetProperty("revision").GetUInt32());
        await Refused(409, "retention_shorter", To(Notice.Id));
        await Refused(409, "retention_shorter", To(null));
        await Rule(Notice, 7);
        await Ok(To(Notice.Id));
    }

    [Fact]
    public async Task An_archived_document_is_read_only()
    {
        var (open, _) = await Published(Policy);
        await Refused(409, "still_in_use", TryPost("boss", $"/api/documents/{open}/archive"));
        var (draft, _) = await Draft(Policy);
        await Refused(409, "still_in_use", TryPost("boss", $"/api/documents/{draft}/archive"));

        var (document, _) = await Published(Policy, -400, -30);
        await Refused(403, "forbidden", TryPost("member", $"/api/documents/{document}/archive"));
        await Ok(TryPost("boss", $"/api/documents/{document}/archive"));
        await Refused(409, "archived", TryPost("member", $"/api/documents/{document}/checkout"));
        await Refused(409, "archived", Delete("member", document));
        var seen = await Get(await As("member"), $"/api/documents/{document}");
        Assert.NotNull(seen.GetProperty("archivedAt").GetString());
        Assert.DoesNotContain("edit", seen.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(HttpStatusCode.OK, (await (await As("member")).GetAsync($"/api/documents/{document}/events")).StatusCode);
        await Ok(TryPost("boss", $"/api/documents/{document}/unarchive"));
        await Ok(TryPost("member", $"/api/documents/{document}/checkout"));
    }

    [Theory]
    [InlineData("Retired", 5, -100, -30, 5 * 365)]
    [InlineData("Effective", 1, -500, -30, -100)]
    [InlineData("Retired", 5, -100, null, null)] // Still in force: the time has not started.
    [InlineData("Retired", null, -100, -30, null)]
    public void Retention_counts_from_the_chosen_day(string from, int? years, int effective, int? retired, int? about)
    {
        var today = new DateOnly(2026, 12, 25);
        var type = new DocumentType { Name = "x", Signature = SignatureLevel.S1, RetentionYears = years, RetentionFrom = Enum.Parse<RetentionStart>(from) };
        var version = new Core.Documents.Version
        {
            DocumentId = Guid.Empty, Number = 1, Size = 1, UploadedById = Guid.Empty, Stage = retired is null ? Stage.Effective : Stage.Retired,
            EffectiveOn = today.AddDays(effective), RetiredOn = retired is null ? null : today.AddDays(retired.Value),
        };
        var draft = new Core.Documents.Version { DocumentId = Guid.Empty, Number = 2, Size = 1, UploadedById = Guid.Empty };
        var until = Retention.Until(type, [version, draft]);
        if (about is null) Assert.Null(until);
        else Assert.InRange(until!.Value.DayNumber - today.DayNumber, about.Value - 40, about.Value + 40);
        Assert.Null(Retention.Until(type, [draft]));
    }

    [Fact]
    public async Task A_bad_rule_is_refused()
    {
        var admin = await As("admin");
        foreach (var (years, months) in new (int?, int?)[] { (0, null), (101, null), (null, 0), (null, 121) })
            await Refused(422, "bad_rule", admin.PatchAsJsonAsync($"/api/admin/document-types/{Policy.Id}",
                new { name = Policy.Name, signature = "S1", active = true, retentionYears = years, reviewMonths = months }));
    }
}
