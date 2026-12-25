using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Spaces;

namespace TraceCase.Tests;

public class AccessTests(Fixture fixture) : ApiTest(fixture)
{
    World world = null!;
    readonly Dictionary<string, Guid> ids = [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        world = await World.Build(db, async (login, duties) =>
        {
            var person = await Person(login, duties);
            ids[login] = person.Id;
            return person;
        });
    }

    AccessPolicy Policy(TraceDb db) => new(db, new OrganizationCalendar(Clock, TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei")));

    async Task<int> Try(string who, Guid document, DocAction action = DocAction.Read)
    {
        await using var db = Db();
        try
        {
            await Policy(db).Demand(ids[who], document, action);
            return 200;
        }
        catch (Fault fault)
        {
            Assert.Equal(fault.Status == 404 ? "not_found" : "forbidden", fault.Code);
            return fault.Status;
        }
    }

    async Task<T> Add<T>(T entity) where T : class
    {
        await using var db = Db();
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    [Theory]
    //                    Read Edit Share Outside Manage
    [InlineData("viewer", 200, 403, 403, 403, 403)]
    [InlineData("member", 200, 200, 200, 403, 403)]
    [InlineData("boss", 200, 200, 200, 200, 200)]
    [InlineData("clerk", 200, 200, 200, 403, 403)] // A sub-department belongs to its parent.
    [InlineData("hr", 404, 404, 404, 404, 404)]
    [InlineData("hrboss", 404, 404, 404, 404, 404)]
    [InlineData("admin", 404, 404, 404, 404, 404)] // Duties never open documents.
    public async Task Role_matrix(string who, params int[] expected)
    {
        var actual = new List<int>();
        foreach (var action in Enum.GetValues<DocAction>()) actual.Add(await Try(who, world.Budget.Id, action));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task A_parent_department_does_not_see_the_child_space()
    {
        await using var db = Db();
        var ledger = World.File(db, world.AccountingSpace, "傳票.pdf", ids["clerk"]);
        await db.SaveChangesAsync();
        Assert.Equal((200, 404, 404), (await Try("clerk", ledger.Id), await Try("member", ledger.Id), await Try("boss", ledger.Id)));
    }

    [Fact]
    public async Task Moving_a_person_changes_access_immediately()
    {
        await Sql($"update positions set department_id = '{world.Hr.Id}' where person_id = '{ids["clerk"]}'");
        Assert.Equal(404, await Try("clerk", world.Budget.Id));
        await Sql($"update people set active = false where id = '{ids["member"]}'");
        Assert.Equal(404, await Try("member", world.Budget.Id));
    }

    [Fact]
    public async Task Positions_and_shares_stop_at_the_boundary()
    {
        // 23:30 in Taipei on 30 June, which is still 30 June in the organization but 15:30 UTC.
        var evening = new DateTimeOffset(2027, 6, 30, 23, 30, 0, TimeSpan.FromHours(8));
        Clock.Offset = evening - DateTimeOffset.UtcNow;
        await Sql($"update positions set \"to\" = '2027-06-30' where person_id = '{ids["member"]}'");
        await Add(new Grant { SpaceId = world.FinanceSpace.Id, DocumentId = world.Budget.Id, Kind = PrincipalKind.Person, PrincipalId = ids["hr"], Role = SpaceRole.Viewer, ExpiresAt = evening.AddMinutes(10).ToUniversalTime() });
        Assert.Equal((200, 200), (await Try("member", world.Budget.Id), await Try("hr", world.Budget.Id)));
        Clock.Offset += TimeSpan.FromMinutes(10);
        Assert.Equal((200, 404), (await Try("member", world.Budget.Id), await Try("hr", world.Budget.Id)));
        Clock.Offset += TimeSpan.FromMinutes(20);
        Assert.Equal(404, await Try("member", world.Budget.Id));
    }

    [Fact]
    public async Task A_restricted_folder_hides_from_members_but_not_managers()
    {
        await using var db = Db();
        var folder = new Folder { SpaceId = world.FinanceSpace.Id, Name = "薪資", Restricted = true };
        folder.AccessRootId = folder.Id;
        db.Add(folder);
        var pay = World.File(db, world.FinanceSpace, "薪資.csv", ids["boss"], folder);
        db.Add(World.Grant(world.FinanceSpace, PrincipalKind.Person, ids["hr"], SpaceRole.Viewer, folder));
        await db.SaveChangesAsync();
        Assert.Equal((200, 404, 404, 200), (await Try("boss", pay.Id), await Try("member", pay.Id), await Try("viewer", pay.Id), await Try("hr", pay.Id)));
        Assert.Equal(404, await Try("hr", world.Budget.Id));
    }

    [Fact]
    public async Task A_suspended_share_gives_nothing()
    {
        await using var db = Db();
        var share = World.Grant(world.FinanceSpace, PrincipalKind.Department, world.Hr.Id, SpaceRole.Editor, document: world.Budget);
        db.Add(share);
        await db.SaveChangesAsync();
        Assert.Equal((200, 403), (await Try("hr", world.Budget.Id, DocAction.Edit), await Try("hr", world.Budget.Id, DocAction.ShareOutsideSpace)));
        share.SuspendedAt = Clock.GetUtcNow();
        await db.SaveChangesAsync();
        Assert.Equal(404, await Try("hr", world.Budget.Id));
    }

    [Fact]
    public async Task Unchecked_files_are_seen_only_by_their_uploader_and_responsible_person()
    {
        await using var db = Db();
        var fresh = World.File(db, world.FinanceSpace, "新檔.pdf", ids["member"], safety: Safety.Checking);
        await db.SaveChangesAsync();
        Assert.Equal((200, 404, 404), (await Try("member", fresh.Id), await Try("boss", fresh.Id), await Try("viewer", fresh.Id)));
        await Sql($"update documents set deleted_at = now()");
        Assert.Equal((404, 404), (await Try("member", fresh.Id), await Try("boss", world.Budget.Id)));
    }

    /// <summary>Compares the SQL with a plain loop over the same random organization.</summary>
    [Fact]
    public async Task Visible_Demand_and_RoleIn_agree_with_a_plain_reading_of_the_rules()
    {
        var random = new Random(20261224);
        T Pick<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];
        await using var db = Db();
        await Sql("delete from grants; delete from positions");

        List<Department> departments = [];
        for (var i = 0; i < 6; i++)
            departments.Add(new() { Code = "R" + i, Name = "R" + i, ParentId = i > 0 && random.Next(3) > 0 ? Pick(departments).Id : null });
        List<Space> spaces = [.. Enumerable.Range(0, 3).Select(i => new Space { Kind = SpaceKind.Project, Name = "S" + i })];
        List<Folder> folders = [];
        for (var i = 0; i < 18; i++)
        {
            var parent = folders.Count > 0 && random.Next(3) > 0 ? Pick(folders) : null;
            var folder = new Folder { SpaceId = parent?.SpaceId ?? Pick(spaces).Id, ParentId = parent?.Id, Name = "F" + i, Restricted = random.Next(3) == 0 };
            folder.AccessRootId = folder.Restricted ? folder.Id : parent?.AccessRootId;
            folders.Add(folder);
        }
        db.AddRange(departments);
        db.AddRange(spaces);
        db.AddRange(folders);
        var people = ids.Values.ToList();
        List<Document> documents = [];
        for (var i = 0; i < 40; i++)
        {
            var folder = random.Next(4) > 0 ? Pick(folders) : null;
            documents.Add(World.File(db, folder is null ? Pick(spaces) : spaces.Single(s => s.Id == folder.SpaceId), "D" + i, Pick(people), folder, random.Next(5) == 0 ? Safety.Checking : Safety.Available));
        }
        // Half are controlled. Viewers may read those only after a version took effect.
        var type = await db.DocumentTypes.FirstAsync();
        HashSet<Guid> closed = [];
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        foreach (var d in documents.Where((_, i) => i % 2 == 0))
        {
            d.TypeId = type.Id;
            var version = db.Versions.Local.Single(v => v.DocumentId == d.Id);
            (version.Stage, version.EffectiveOn) = random.Next(3) switch { 0 => (Stage.Effective, today.AddDays(-1)), 1 => (Stage.Approved, today.AddDays(1)), _ => (Stage.Draft, (DateOnly?)null) };
            if (version.Stage != Stage.Effective) closed.Add(d.Id);
        }
        List<Position> positions = [];
        foreach (var person in people)
            for (var i = random.Next(3); i >= 0; i--)
                positions.Add(World.Seat(person, Pick(departments), random.Next(3) == 0, random.Next(4) == 0 ? new DateOnly(2021, 1, 1) : null));
        db.AddRange(positions);
        List<Grant> grants = [];
        for (var i = 0; i < 200; i++)
        {
            var kind = Pick(Enum.GetValues<PrincipalKind>());
            var principal = kind == PrincipalKind.Person ? Pick(people) : Pick(departments).Id;
            var scope = random.Next(3);
            var folder = scope == 1 ? Pick(folders) : null;
            var document = scope == 2 ? Pick(documents) : null;
            var space = folder?.SpaceId ?? document?.SpaceId ?? Pick(spaces).Id;
            if (grants.Any(g => (g.SpaceId, g.FolderId, g.DocumentId, g.Kind, g.PrincipalId) == (space, folder?.Id, document?.Id, kind, principal))) continue;
            grants.Add(new()
            {
                SpaceId = space, FolderId = folder?.Id, DocumentId = document?.Id, Kind = kind, PrincipalId = principal,
                Role = scope == 0 ? Pick(Enum.GetValues<SpaceRole>()) : (SpaceRole)random.Next(1, 3),
                ExpiresAt = random.Next(5) == 0 ? DateTimeOffset.UtcNow.AddDays(random.Next(2) == 0 ? -1 : 1) : null,
                SuspendedAt = random.Next(8) == 0 ? DateTimeOffset.UtcNow : null,
                MembersOnly = scope == 2 && random.Next(2) == 0,
            });
        }
        db.AddRange(grants);
        await db.SaveChangesAsync();

        bool Under(Guid department, Guid ancestor)
        {
            for (Guid? at = department; at is not null; at = departments.Single(d => d.Id == at).ParentId)
                if (at == ancestor) return true;
            return false;
        }
        bool Holds(Guid person, Grant g) => g.SuspendedAt is null && !(g.ExpiresAt < DateTimeOffset.UtcNow) && g.Kind switch
        {
            PrincipalKind.Person => g.PrincipalId == person,
            PrincipalKind.Department => positions.Any(p => p.PersonId == person && p.To is null && Under(p.DepartmentId, g.PrincipalId)),
            _ => positions.Any(p => p.PersonId == person && p.To is null && p.IsManager && p.DepartmentId == g.PrincipalId),
        };
        SpaceRole? Role(Guid person, Guid space, Guid? folderId, Guid? documentId)
        {
            var root = folders.SingleOrDefault(f => f.Id == folderId)?.AccessRootId;
            var held = grants.Where(g => Holds(person, g) && g.SpaceId == space && g.DocumentId is null && (g.FolderId == root || g.FolderId is null && g.Role == SpaceRole.Manager)).ToList();
            var member = held.Count > 0;
            held.AddRange(grants.Where(g => Holds(person, g) && documentId is not null && g.DocumentId == documentId && (member || !g.MembersOnly)));
            return held.Count == 0 ? null : held.Max(g => g.Role);
        }

        var seen = 0;
        await using var fresh = Db();
        var policy = Policy(fresh);
        foreach (var person in people)
        {
            var visible = (await (await policy.Visible(person)).Select(d => d.Id).ToListAsync()).ToHashSet();
            var opens = await (await policy.Shown(person)).Select(s => s.DocumentId).ToListAsync();
            Assert.Equal(opens.Count, opens.Distinct().Count());
            foreach (var d in documents)
            {
                var role = d.CurrentVersion is null && d.ResponsibleId != person ? null : Role(person, d.SpaceId, d.FolderId, d.Id);
                if (role == SpaceRole.Viewer && closed.Contains(d.Id) && d.ResponsibleId != person) role = null;
                seen += role is null ? 0 : 1;
                Assert.Equal(role is not null, visible.Contains(d.Id));
                Assert.Equal(role, await policy.RoleOn(person, d.Id));
                Assert.Equal(role is not null && d.CurrentVersion is not null && (role >= SpaceRole.Editor || !closed.Contains(d.Id) || d.ResponsibleId == person), opens.Contains(d.Id));
                var login = ids.Single(i => i.Value == person).Key;
                Assert.Equal(role is null ? 404 : 200, await Try(login, d.Id));
                Assert.Equal(role is null ? 404 : role >= SpaceRole.Editor ? 200 : 403, await Try(login, d.Id, DocAction.Edit));
                Assert.Equal(role is null ? 404 : role >= SpaceRole.Manager ? 200 : 403, await Try(login, d.Id, DocAction.Manage));
            }
            foreach (var f in folders) Assert.Equal(Role(person, f.SpaceId, f.Id, null), await policy.RoleIn(person, f.SpaceId, f.Id));
            foreach (var s in spaces) Assert.Equal(Role(person, s.Id, null, null), await policy.RoleIn(person, s.Id, null));
        }
        // In the bin only those who could change a document see it, to put it back.
        await Sql("update documents set deleted_at = now()");
        foreach (var person in people)
        {
            Assert.Empty(await (await policy.Visible(person)).ToListAsync());
            var back = documents.Where(d => (d.CurrentVersion is not null || d.ResponsibleId == person) && Role(person, d.SpaceId, d.FolderId, d.Id) >= SpaceRole.Editor).Select(d => d.Id);
            Assert.Equal(back.Order(), (await (await policy.Restorable(person)).Select(d => d.Id).ToListAsync()).Order());
        }
        Assert.InRange(seen, 40, documents.Count * people.Count - 40); // The random data must exercise both answers.
    }
}
