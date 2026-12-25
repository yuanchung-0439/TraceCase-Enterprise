using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Signing;

namespace TraceCase.Api.Endpoints;

public sealed record DepartmentView(Guid Id, string Code, string Name, Guid? ParentId, uint Revision);
public sealed record PersonView(Guid Id, string Login, string Name, bool Active, IReadOnlyList<Duty> Duties, bool External, IReadOnlyList<PositionView> Positions, uint Revision, string? Email, bool Waiting);
public sealed record AccountChangeView(Guid Id, string Login, string Name, IReadOnlyList<Duty> Grants, bool ResetsPassword, string? Issuer, string? Subject, AccountChangeState State,
    string ProposedBy, DateTimeOffset ProposedAt, string? DecidedBy, DateTimeOffset? DecidedAt, string? Note, bool CanApprove);
/// <summary>The public part of a person's own card.</summary>
public sealed record CardView(string Subject, string Thumbprint, DateTimeOffset NotAfter);
public sealed record Page<T>(IReadOnlyList<T> Items, string? Next);

static class AdminEndpoints
{
    const int PageSize = 50;

    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireDuty(Duty.PlatformAdmin);

        // For everyone who submits a document, so it says nothing but the names.
        app.MapGet("/api/people/signers", async (PersonCertificates cards) =>
            await cards.Able().OrderBy(p => p.Name).Take(500).Select(p => new PersonRef(p.Id, p.Name)).ToListAsync());

        admin.MapGet("/departments", async (TraceDb db) =>
            (await db.Departments.AsNoTracking().OrderBy(d => d.Code).ToListAsync()).Select(View).ToList());
        admin.MapPost("/departments", async (DepartmentInput input, Organization organization, HttpContext http) =>
            View(await organization.CreateDepartment(http.PersonId(), input)));
        admin.MapPatch("/departments/{id:guid}", async (Guid id, DepartmentInput input, Organization organization, HttpContext http) =>
            View(await organization.UpdateDepartment(http.PersonId(), id, http.Revision(), input)));

        admin.MapGet("/people", async (TraceDb db, string? q, string? cursor) =>
        {
            var people = db.People.AsNoTracking().Include(p => p.Positions).ThenInclude(p => p.Department).AsQueryable();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = Like.Contains(q);
                people = people.Where(p => EF.Functions.ILike(p.Login, like, "\\") || EF.Functions.ILike(p.Name, like, "\\"));
            }
            if (!string.IsNullOrEmpty(cursor)) people = people.Where(p => string.Compare(p.Login, cursor) > 0);
            var rows = await people.OrderBy(p => p.Login).Take(PageSize + 1).ToListAsync();
            return new Page<PersonView>(await Views(db, [.. rows.Take(PageSize)]), rows.Count > PageSize ? rows[PageSize - 1].Login : null);
        });
        admin.MapPost("/people", async (PersonInput input, Organization organization, TraceDb db, HttpContext http) =>
            (await Views(db, [await organization.CreatePerson(http.PersonId(), input)])).Single());
        admin.MapPatch("/people/{id:guid}", async (Guid id, PersonChange change, Organization organization, TraceDb db, HttpContext http) =>
        {
            await organization.UpdatePerson(http.PersonId(), id, http.Revision(), change);
            return await Reload(db, id);
        });
        admin.MapPut("/people/{id:guid}/positions", async (Guid id, PositionInput[] input, Organization organization, TraceDb db, HttpContext http) =>
        {
            await organization.SetPositions(http.PersonId(), id, http.Revision(), input);
            return await Reload(db, id);
        });
        admin.MapGet("/people/{id:guid}/certificate", async (Guid id, TraceDb db) =>
            View(await db.PersonCertificates.AsNoTracking().SingleOrDefaultAsync(c => c.PersonId == id) ?? throw AccessPolicy.Missing()));
        admin.MapPut("/people/{id:guid}/certificate", async (Guid id, PersonCertificates cards, HttpContext http) =>
            View(await cards.Register(http.PersonId(), id, await ApprovalEndpoints.Body(http, 64 * 1024))));
        admin.MapDelete("/people/{id:guid}/certificate", async (Guid id, PersonCertificates cards, HttpContext http) =>
        {
            await cards.Remove(http.PersonId(), id);
            return Results.NoContent();
        });

        var changes = app.MapGroup("/api/admin/account-changes").RequireDuty(Organization.Deciders);
        changes.MapGet("/", async (TraceDb db, HttpContext http) =>
        {
            var me = http.PersonId();
            var rows = await db.AccountChanges.AsNoTracking().Include(c => c.Person).OrderBy(c => c.State != AccountChangeState.Waiting).ThenByDescending(c => c.ProposedAt).Take(100).ToListAsync();
            var ids = rows.SelectMany(c => new[] { c.ProposedById, c.DecidedById ?? c.ProposedById }).ToHashSet();
            var names = await db.People.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
            return rows.Select(c => new AccountChangeView(c.Id, c.Person.Login, c.Person.Name, AuthEndpoints.Split(c.Grants), c.ResetsPassword, c.Issuer, c.Subject, c.State,
                names[c.ProposedById], c.ProposedAt, c.DecidedById is { } by ? names[by] : null, c.DecidedAt, c.Note,
                c.State == AccountChangeState.Waiting && c.ProposedById != me && c.PersonId != me)).ToList();
        });
        changes.MapPost("/{id:guid}/decide", async (Guid id, VerdictInput input, Organization organization, HttpContext http) =>
        {
            await organization.DecideAccount(http.PersonId(), id, input.Approve, input.Note);
            return Results.NoContent();
        });
    }

    static async Task<PersonView> Reload(TraceDb db, Guid id) =>
        (await Views(db, [await db.People.AsNoTracking().Include(p => p.Positions).ThenInclude(p => p.Department).SingleAsync(p => p.Id == id)])).Single();

    static async Task<List<PersonView>> Views(TraceDb db, List<Person> people)
    {
        var ids = people.Select(p => p.Id).ToList();
        var waiting = await db.AccountChanges.Where(c => ids.Contains(c.PersonId) && c.State == AccountChangeState.Waiting).Select(c => c.PersonId).ToListAsync();
        return [.. people.Select(p => View(p, waiting.Contains(p.Id)))];
    }

    static CardView View(PersonCertificate c) => new(c.Subject, c.Thumbprint, c.NotAfter);

    static DepartmentView View(Department d) => new(d.Id, d.Code, d.Name, d.ParentId, d.Revision);

    static PersonView View(Person p, bool waiting) => new(p.Id, p.Login, p.Name, p.Active, AuthEndpoints.Split(p.Duties), p.Subject is not null, AuthEndpoints.Positions(p), p.Revision, p.Email, waiting);
}
