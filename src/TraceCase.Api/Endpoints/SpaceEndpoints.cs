using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Spaces;

namespace TraceCase.Api.Endpoints;

/// <summary>Role is null for someone who was only given a folder inside the space.</summary>
public sealed record AdminSpaceView(Guid Id, SpaceKind Kind, string Name, bool Managed);
public sealed record SpaceView(Guid Id, SpaceKind Kind, string Name, SpaceRole? Role);
public sealed record FolderView(Guid Id, Guid SpaceId, Guid? ParentId, string Name, bool Restricted, SpaceRole? Role, uint Revision);
public sealed record GrantView(Guid Id, Guid? FolderId, PrincipalKind Kind, Guid PrincipalId, string PrincipalName, SpaceRole Role, DateTimeOffset? ExpiresAt, bool Suspended);
public sealed record Colleague(Guid Id, string Name, string? DepartmentName);
public sealed record NamedDepartment(Guid Id, string Name);
public sealed record DirectoryView(IReadOnlyList<Colleague> People, IReadOnlyList<NamedDepartment> Departments);

static class SpaceEndpoints
{
    public static void MapSpaces(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/spaces", async (TraceDb db, AccessPolicy access, SpaceService spaces, HttpContext http) =>
        {
            await spaces.EnsurePersonal(http.PersonId());
            var held = access.Held(http.PersonId()).Where(g => g.DocumentId == null);
            return await db.Spaces.Where(s => held.Any(g => g.SpaceId == s.Id))
                .OrderBy(s => s.Kind).ThenBy(s => s.Name)
                .Select(s => new SpaceView(s.Id, s.Kind, s.Name, held.Where(g => g.SpaceId == s.Id && g.FolderId == null).Max(g => (SpaceRole?)g.Role)))
                .ToListAsync();
        });
        app.MapPost("/api/spaces", async (SpaceInput input, SpaceService spaces, AccessPolicy access, HttpContext http) =>
        {
            var space = await spaces.Create(http.Actor(), input);
            return new SpaceView(space.Id, space.Kind, space.Name, await access.RoleIn(http.PersonId(), space.Id, null));
        });
        app.MapGet("/api/admin/spaces", (TraceDb db, SpaceService spaces) =>
        {
            var managed = spaces.Managed();
            return db.Spaces.Where(s => s.Kind != SpaceKind.Personal).OrderBy(s => s.Kind).ThenBy(s => s.Name)
                .Select(s => new AdminSpaceView(s.Id, s.Kind, s.Name, managed.Contains(s.Id))).ToListAsync();
        })
            .RequireDuty(Duty.PlatformAdmin);

        app.MapGet("/api/spaces/{id:guid}/folders", async (Guid id, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            await access.DemandSpace(http.PersonId(), id);
            var held = access.Held(http.PersonId()).Where(g => g.SpaceId == id && g.DocumentId == null);
            return await db.Folders
                .Where(f => f.SpaceId == id && held.Any(g => g.FolderId == f.AccessRootId || g.FolderId == null && g.Role == SpaceRole.Manager))
                .OrderBy(f => f.Name)
                .Select(f => new FolderView(f.Id, f.SpaceId, f.ParentId, f.Name, f.Restricted,
                    held.Where(g => g.FolderId == f.AccessRootId || g.FolderId == null && g.Role == SpaceRole.Manager).Max(g => (SpaceRole?)g.Role), f.Revision))
                .ToListAsync();
        });
        app.MapPost("/api/folders", async (FolderInput input, SpaceService spaces, AccessPolicy access, HttpContext http) =>
            await View(await spaces.CreateFolder(http.PersonId(), input), access, http));
        app.MapPatch("/api/folders/{id:guid}", async (Guid id, FolderChange change, SpaceService spaces, AccessPolicy access, HttpContext http) =>
            await View(await spaces.UpdateFolder(http.PersonId(), id, http.Revision(), change), access, http));

        app.MapGet("/api/spaces/{id:guid}/grants", async (Guid id, Guid? folderId, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            if (!http.Actor().Duties.HasFlag(Duty.PlatformAdmin)) await access.DemandPlace(http.PersonId(), id, null, SpaceRole.Manager);
            return await Views(db, db.Grants.Where(g => g.SpaceId == id && g.DocumentId == null && g.FolderId == folderId));
        });
        app.MapPost("/api/spaces/{id:guid}/grants", async (Guid id, GrantInput input, SpaceService spaces, TraceDb db, HttpContext http) =>
        {
            var grant = await spaces.GrantAccess(http.Actor(), id, input);
            return (await Views(db, db.Grants.Where(g => g.Id == grant.Id))).Single();
        });
        app.MapDelete("/api/grants/{id:guid}", async (Guid id, SpaceService spaces, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            var grant = await db.Grants.SingleOrDefaultAsync(g => g.Id == id) ?? throw AccessPolicy.Missing();
            if (grant.DocumentId is { } document) await access.Demand(http.PersonId(), document, DocAction.Share);
            else await access.DemandPlace(http.PersonId(), grant.SpaceId, null, SpaceRole.Manager);
            await spaces.Revoke(http.Actor(), grant);
            return Results.NoContent();
        });

        app.MapGet("/api/directory", async (string q, TraceDb db, OrganizationCalendar calendar) =>
        {
            var (like, today) = (Like.Contains(q), calendar.Today);
            var people = await db.People.Where(p => p.Active && (EF.Functions.ILike(p.Name, like, "\\") || EF.Functions.ILike(p.Login, like, "\\")))
                .OrderBy(p => p.Name).Take(20)
                .Select(p => new Colleague(p.Id, p.Name, p.Positions.Where(x => x.From <= today && (x.To == null || x.To >= today))
                    .OrderBy(x => x.Kind).Select(x => x.Department.Name).FirstOrDefault())).ToListAsync();
            var departments = await db.Departments.Where(d => EF.Functions.ILike(d.Name, like, "\\") || EF.Functions.ILike(d.Code, like, "\\"))
                .OrderBy(d => d.Name).Take(20).Select(d => new NamedDepartment(d.Id, d.Name)).ToListAsync();
            return new DirectoryView(people, departments);
        });
    }

    static async Task<FolderView> View(Folder f, AccessPolicy access, HttpContext http) =>
        new(f.Id, f.SpaceId, f.ParentId, f.Name, f.Restricted, await access.RoleIn(http.PersonId(), f.SpaceId, f.Id), f.Revision);

    public static Task<List<GrantView>> Views(TraceDb db, IQueryable<Grant> grants) =>
        grants.OrderByDescending(g => g.Role).ThenBy(g => g.Id).Select(g => new GrantView(g.Id, g.FolderId, g.Kind, g.PrincipalId,
            (g.Kind == PrincipalKind.Person
                ? db.People.Where(p => p.Id == g.PrincipalId).Select(p => p.Name).FirstOrDefault()
                : db.Departments.Where(d => d.Id == g.PrincipalId).Select(d => d.Name).FirstOrDefault()) ?? "",
            g.Role, g.ExpiresAt, g.SuspendedAt != null)).ToListAsync();
}
