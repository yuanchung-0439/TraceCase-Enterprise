using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;

namespace TraceCase.Api.Endpoints;

public sealed record RouteStepView(string Name, StepMode Mode, Who Who, PersonRef? Person, Duty? Duty, Level? FromLevel, decimal? FromAmount, int DueDays);
public sealed record RouteView(ApprovalKind Kind, TypeRef? Type, Level? Level, IReadOnlyList<RouteStepView> Steps, uint Revision);
public sealed record DelegationView(PersonRef Delegate, DateOnly From, DateOnly To);

static class RouteEndpoints
{
    public static void MapRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/routes", (TraceDb db) => Routes(db)).RequireDuty(Duty.Records);
        app.MapPut("/api/admin/routes", async (RouteInput input, Routes routes, TraceDb db, HttpContext http) =>
        {
            await routes.Save(http.PersonId(), input);
            return await Routes(db);
        }).RequireDuty(Duty.Records);
        app.MapGet("/api/me/delegations", (TraceDb db, HttpContext http) => Delegations(db, http.PersonId()));
        app.MapPut("/api/me/delegations", async (DelegationInput[] input, Delegations delegations, TraceDb db, HttpContext http) =>
        {
            await delegations.Save(http.PersonId(), input);
            return await Delegations(db, http.PersonId());
        });
    }

    static async Task<List<RouteView>> Routes(TraceDb db)
    {
        var types = await db.DocumentTypes.Select(t => new TypeRef(t.Id, t.Name, t.Signature)).ToDictionaryAsync(t => t.Id);
        var routes = await db.Routes.AsNoTracking().OrderBy(r => r.Kind).ThenBy(r => r.TypeId).ThenBy(r => r.Level).ToListAsync();
        var names = await ApprovalEndpoints.Names(db, routes.SelectMany(r => r.Steps).Select(s => s.PersonId).OfType<Guid>());
        return [.. routes.Select(r => new RouteView(r.Kind, r.TypeId is { } type ? types[type] : null, r.Level,
            [.. r.Steps.Select(s => new RouteStepView(s.Name, s.Mode, s.Who, s.PersonId is { } person ? names[person] : null, s.Duty, s.FromLevel, s.FromAmount, s.DueDays))], r.Revision))];
    }

    static Task<List<DelegationView>> Delegations(TraceDb db, Guid me) =>
        db.Delegations.Where(d => d.PersonId == me).OrderBy(d => d.From)
            .Select(d => new DelegationView(db.People.Where(p => p.Id == d.DelegateId).Select(p => new PersonRef(p.Id, p.Name)).First(), d.From, d.To)).ToListAsync();
}
