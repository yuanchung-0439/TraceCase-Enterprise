using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Security;

namespace TraceCase.Api.Endpoints;

public sealed record CaseView(Guid Id, long Number, CaseKind Kind, CaseState State, PersonRef? Subject, string? Detail, int Count, DateTimeOffset OpenedAt, DateTimeOffset LastAt,
    PersonRef? Owner, string? Conclusion, PersonRef? ConcludedBy, PersonRef? ReviewedBy, DateTimeOffset? ClosedAt);
public sealed record CaseNoteView(string Person, CaseStep Step, string Text, DateTimeOffset At);
/// <summary>Events are the newest 100 of the account, for the kinds of action the case is about.</summary>
public sealed record CaseDetail(CaseView Case, IReadOnlyList<CaseNoteView> Notes, IReadOnlyList<EventView> Events, bool CanReview);
public sealed record VerdictInput(bool Approve, string Note);
public sealed record PolicyInput(PolicyTerms Terms, string Reason);
public sealed record PolicyRef(int Revision);
public sealed record PolicyView(int Revision, PolicyState State, PolicyTerms Terms, string Reason, string ProposedBy, DateTimeOffset ProposedAt, string? DecidedBy, DateTimeOffset? DecidedAt, string? Note, bool CanDecide);
/// <summary>When the audit log last matched its chain, and the open case when it did not. All null before the first check.</summary>
public sealed record ChainView(DateOnly? Day, long? Position, DateTimeOffset? At, bool Signed, int LockDays, Guid? CaseId, int Problems, DateTimeOffset? FoundAt);
public sealed record PoliciesView(PolicyTerms Current, PolicyTerms Initial, IReadOnlyList<PolicyView> History);

static class SecurityEndpoints
{
    const int PageSize = 50;

    public static void MapSecurity(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/audit/chain", async (TraceDb db, AuditChain chain) =>
        {
            var seal = await db.AuditSeals.AsNoTracking().OrderByDescending(s => s.Day).FirstOrDefaultAsync();
            var open = await db.SecurityCases.AsNoTracking().SingleOrDefaultAsync(c => c.Kind == CaseKind.AuditChain && c.State != CaseState.Closed);
            return new ChainView(seal?.Day, seal?.Position, seal?.At, seal?.SignedAt is not null, chain.LockDays, open?.Id, open?.Count ?? 0, open?.LastAt);
        }).RequireDuty(Duty.Audit);

        var security = app.MapGroup("/api/security").RequireDuty(Duty.Security | Duty.Audit);
        security.MapGet("/cases", async (SecurityCases cases, TraceDb db, HttpContext http, CaseState? state, long? cursor) =>
        {
            var found = cases.Visible(http.PersonId()).Where(c => (state == null || c.State == state) && (cursor == null || c.Number < cursor));
            var rows = await Cases(db, found.OrderByDescending(c => c.Number).Take(PageSize + 1));
            return new Page<CaseView>([.. rows.Take(PageSize)], rows.Count > PageSize ? rows[PageSize - 1].Number.ToString(CultureInfo.InvariantCulture) : null);
        });
        security.MapGet("/cases/{id:guid}", async (Guid id, SecurityCases cases, TraceDb db, HttpContext http) =>
        {
            var one = (await Cases(db, cases.Visible(http.PersonId()).Where(c => c.Id == id))).SingleOrDefault() ?? throw AccessPolicy.Missing();
            var notes = await db.CaseNotes.Where(n => n.CaseId == id).OrderBy(n => n.Id)
                .Select(n => new CaseNoteView(db.People.Where(p => p.Id == n.PersonId).Select(p => p.Name).First(), n.Step, n.Text, n.At)).ToListAsync();
            var (subject, from, to) = (one.Subject?.Id, one.OpenedAt.AddHours(-1), one.OpenedAt.AddHours(24));
            string[] actions = one.Kind == CaseKind.SignInGuessing ? ["session.start", "session.confirm"] : ["download.start", "document.edit"];
            var events = subject is null ? [] : await DocumentEndpoints.Events(db, db.AuditEvents.Where(e => e.ActorId == subject && e.At > from && e.At < to && actions.Contains(e.Action)), 100);
            return new CaseDetail(one, notes, events, one.State == CaseState.Review && one.ConcludedBy?.Id != http.PersonId());
        });
        security.MapPost("/cases/{id:guid}/take", async (Guid id, SecurityCases cases, HttpContext http) =>
        {
            await cases.Take(http.PersonId(), id);
            return Results.NoContent();
        });
        security.MapPost("/cases/{id:guid}/notes", async (Guid id, NoteInput input, SecurityCases cases, HttpContext http) =>
        {
            await cases.Note(http.PersonId(), id, input.Note);
            return Results.NoContent();
        });
        security.MapPost("/cases/{id:guid}/conclude", async (Guid id, NoteInput input, SecurityCases cases, HttpContext http) =>
        {
            await cases.Conclude(http.PersonId(), id, input.Note);
            return Results.NoContent();
        });
        security.MapPost("/cases/{id:guid}/review", async (Guid id, VerdictInput input, SecurityCases cases, HttpContext http) =>
        {
            await cases.Review(http.PersonId(), id, input.Approve, input.Note);
            return Results.NoContent();
        });

        security.MapGet("/policies", async (LevelPolicies policies, TraceDb db, HttpContext http) =>
        {
            var me = http.PersonId();
            return new PoliciesView(await policies.Current(), policies.Initial, await db.LevelPolicies.OrderByDescending(p => p.Revision).Take(PageSize).Select(p => new PolicyView(p.Revision, p.State, p.Terms, p.Reason,
                db.People.Where(x => x.Id == p.ProposedById).Select(x => x.Name).First(), p.ProposedAt, db.People.Where(x => x.Id == p.DecidedById).Select(x => x.Name).FirstOrDefault(), p.DecidedAt, p.Note,
                p.State == PolicyState.Proposed && p.ProposedById != me)).ToListAsync());
        });
        security.MapPost("/policies", async (PolicyInput input, LevelPolicies policies, HttpContext http) =>
            new PolicyRef((await policies.Propose(http.PersonId(), input.Terms, input.Reason)).Revision)).RequireDuty(Duty.Security);
        security.MapPost("/policies/{revision:int}/decide", async (int revision, VerdictInput input, LevelPolicies policies, HttpContext http) =>
        {
            await policies.Decide(http.PersonId(), revision, input.Approve, input.Note);
            return Results.NoContent();
        });
    }

    static async Task<List<CaseView>> Cases(TraceDb db, IQueryable<SecurityCase> cases)
    {
        var rows = await cases.AsNoTracking().ToListAsync();
        var names = await ApprovalEndpoints.Names(db, rows.SelectMany(c => new[] { c.SubjectId, c.OwnerId, c.ConcludedById, c.ReviewedById }).OfType<Guid>());
        PersonRef? Name(Guid? id) => id is { } known ? names[known] : null;
        return [.. rows.Select(c => new CaseView(c.Id, c.Number, c.Kind, c.State, Name(c.SubjectId), c.Detail, c.Count, c.OpenedAt, c.LastAt, Name(c.OwnerId), c.Conclusion, Name(c.ConcludedById), Name(c.ReviewedById), c.ClosedAt))];
    }
}
