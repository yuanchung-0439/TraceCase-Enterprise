using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Approvals;

public enum Who { RequesterManager, DepartmentManager, Duty, Person }

/// <summary>The steps a kind of request goes through. The most specific route for a type or level wins.</summary>
public sealed class Route
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required ApprovalKind Kind { get; init; }
    public Guid? TypeId { get; init; }
    public Level? Level { get; init; }
    public required RouteStep[] Steps { get; set; }
    public uint Revision { get; private set; }
}

/// <summary>With a level or an amount, the step is only needed once either is reached.</summary>
public sealed record RouteStep(string Name, StepMode Mode, Who Who, Guid? PersonId = null, Duty? Duty = null, Level? FromLevel = null, decimal? FromAmount = null, int DueDays = 2)
{
    [JsonIgnore]
    public bool Always => FromLevel is null && FromAmount is null;
    public bool Needed(Level level, decimal? amount) => Always || level >= FromLevel || amount >= FromAmount;
}

public sealed record RouteInput(ApprovalKind Kind, RouteStep[] Steps, Guid? TypeId = null, Level? Level = null, uint? Revision = null);

public sealed class Routes(TraceDb db, AuditLog audit)
{
    static Fault Bad(string message) => new("bad_route", message, 422);

    public async Task<Route> Save(Guid actor, RouteInput input)
    {
        if (input.TypeId is { } type && (input.Kind != ApprovalKind.Publish || !await db.DocumentTypes.AnyAsync(t => t.Id == type))) throw DocumentTypes.Missing();
        if (input.Steps.Length is 0 or > 10) throw Bad("流程需要 1 到 10 個關卡。");
        if (!input.Steps.Any(s => s.Always)) throw Bad("至少要有一個關卡不設條件，否則案件可能沒有人審核就通過。");
        var steps = new List<RouteStep>();
        foreach (var step in input.Steps)
        {
            if (step.DueDays is < 1 or > 30) throw Bad("期限需為 1 到 30 個工作日。");
            if (step.Who == Who.Person && !await db.People.AnyAsync(p => p.Id == step.PersonId && p.Active)) throw Bad($"請為「{step.Name}」選擇使用中的人員。");
            if (step.Who == Who.Duty && !(step.Duty is { } duty && Enum.IsDefined(duty) && duty != Duty.None)) throw Bad($"請為「{step.Name}」選擇職責。");
            steps.Add(step with
            {
                Name = Organization.Text(step.Name, "關卡名稱", 40),
                PersonId = step.Who == Who.Person ? step.PersonId : null,
                Duty = step.Who == Who.Duty ? step.Duty : null,
                Mode = step.Who == Who.Duty ? StepMode.Any : step.Mode, // One person with the duty is enough.
            });
        }
        var route = await db.Routes.SingleOrDefaultAsync(r => r.Kind == input.Kind && r.TypeId == input.TypeId && r.Level == input.Level);
        var before = route?.Steps;
        if (route is null) db.Routes.Add(route = new() { Kind = input.Kind, TypeId = input.TypeId, Level = input.Level, Steps = [.. steps] });
        else
        {
            Organization.Match(route.Revision, input.Revision ?? 0);
            route.Steps = [.. steps];
        }
        audit.Append(new(actor, "route.set", "ok", Detail: new { route.Id, kind = route.Kind.ToString(), route.TypeId, level = route.Level?.ToString(), before, after = route.Steps }));
        await db.SaveChangesAsync();
        return route;
    }
}
