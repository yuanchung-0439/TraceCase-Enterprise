using System.Net.Http.Json;
using System.Text.Json;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class InboxTests(Fixture fixture) : ApprovalTest(fixture)
{
    async Task<List<JsonElement>> Inbox(string who, string view = "Waiting") =>
        [.. (await Get(await As(who), $"/api/inbox?view={view}")).GetProperty("items").EnumerateArray()];

    async Task<string> Listed(string who, string view = "Waiting") => string.Join(",", (await Inbox(who, view)).Select(i => i.GetProperty("id").GetGuid()));

    [Fact]
    public async Task Inbox_lists_only_what_this_person_can_act_on_now()
    {
        await SecondManager();
        await Route(Notice, Step(mode: "All"), Step("稽核", "Duty", duty: "Audit"));
        var id = await Submit("member", (await Draft(Notice)).Version);
        Assert.Equal(($"{id}", $"{id}", "", ""), (await Listed("boss"), await Listed("hr"), await Listed("admin"), await Listed("member")));
        var item = (await Inbox("boss")).Single();
        Assert.Equal(("Publish", "主管", "測試 member", false), (item.GetProperty("kind").GetString(), item.GetProperty("stepName").GetString(), item.GetProperty("requester").GetString(), item.GetProperty("onBehalfOf").ValueKind == JsonValueKind.String));
        Assert.Equal((1, "主管 稽核", false), (item.GetProperty("currentStep").GetInt32(), string.Join(" ", item.GetProperty("steps").EnumerateArray().Select(s => s.GetString())), item.GetProperty("companySignature").GetBoolean()));
        Assert.Matches("^20\\d\\d-\\d{6}$", item.GetProperty("number").GetString());
        await Ok(Approve("boss", id));
        // Done with it, but the step still waits for the other manager.
        Assert.Equal(("", $"{id}", ""), (await Listed("boss"), await Listed("hr"), await Listed("admin")));
        await Ok(Approve("hr", id));
        Assert.Equal(("", $"{id}"), (await Listed("hr"), await Listed("admin")));
    }

    [Fact]
    public async Task Sent_and_finished_follow_the_case()
    {
        var id = await Submit("member", (await Draft(Policy)).Version);
        Assert.Equal(($"{id}", ""), (await Listed("member", "Sent"), await Listed("member", "Finished")));
        await Ok(Approve("boss", id));
        Assert.Equal($"{id}", await Listed("boss", "Finished")); // Finished for boss, although the case goes on.
        Assert.Equal("Open", (await Inbox("boss", "Finished")).Single().GetProperty("state").GetString());
        await Ok(Approve("admin", id));
        Assert.Equal(("", $"{id}", ""), (await Listed("member", "Sent"), await Listed("member", "Finished"), await Listed("hrboss", "Finished")));
    }

    [Fact]
    public async Task Finished_cases_are_all_reachable_page_by_page()
    {
        for (var i = 0; i < 3; i++) await Ok(Act("boss", await Submit("member", (await Draft(Notice)).Version), "return", new { comment = "x" }));
        var (seen, next) = (new List<Guid>(), "");
        do
        {
            var page = await Get(await As("boss"), $"/api/inbox?view=Finished&size=2&cursor={next}");
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
            next = page.GetProperty("next").GetString();
        } while (next is not null);
        Assert.Equal((3, 3), (seen.Count, seen.Distinct().Count()));
    }

    [Fact]
    public async Task Inspection_reviews_appear_in_the_same_inbox()
    {
        var (_, version) = await Publish("奇怪.txt", "x"u8.ToArray(), scan: Scan(verdict: "opaque"));
        var item = (await Inbox("admin")).Single();
        Assert.Equal((version, "Inspection", "奇怪.txt"), (item.GetProperty("id").GetGuid(), item.GetProperty("kind").GetString(), item.GetProperty("documentName").GetString()));
        Assert.Empty(await Inbox("boss"));
        // Nobody reviews their own upload, so it must not wait there either.
        await Sql($"update people set duties = 2 where id = '{Ids["member"]}'");
        Assert.Empty(await Inbox("member"));
    }

    [Fact]
    public async Task Delegate_sees_the_items_and_the_original_person_keeps_them()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Delegate("boss", "hrboss");
        Assert.Equal("測試 boss", (await Inbox("hrboss")).Single().GetProperty("onBehalfOf").GetString());
        Assert.Null((await Inbox("boss")).Single().GetProperty("onBehalfOf").GetString());
        await Ok(Approve("hrboss", id));
        Assert.Equal(("", ""), (await Listed("hrboss"), await Listed("boss")));
    }

    [Fact]
    public async Task Stuck_cases_are_listed_for_records_staff()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        Assert.Empty(await Inbox("admin", "Stuck"));
        await Sql($"update people set active = false where id = '{Ids["boss"]}'");
        Assert.Equal($"{id}", await Listed("admin", "Stuck"));
        await Refused(403, "duty_required", (await As("member")).GetAsync("/api/inbox?view=Stuck"));
    }
}
