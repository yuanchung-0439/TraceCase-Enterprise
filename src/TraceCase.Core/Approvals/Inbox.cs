using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Approvals;

public enum InboxView { Waiting, Sent, Finished, Stuck }
public enum InboxKind { Publish, Download, LowerLevel, External, Destroy, Inspection }

/// <summary>
/// For an inspection, Id is the version and there is no number, step or due time. OnBehalfOf is set while this
/// person stands in for someone. Steps has the names of all steps, so a list can show how far a case is.
/// </summary>
public sealed record InboxItem(Guid Id, string? Number, InboxKind Kind, string DocumentName, string Requester, string? StepName, ApprovalState State, DateTimeOffset? DueAt, DateTimeOffset CreatedAt, string? OnBehalfOf = null,
    DateTimeOffset? ClosedAt = null, IReadOnlyList<string>? Steps = null, int CurrentStep = 0, bool CompanySignature = false, string? Problem = null);
public sealed record InboxPage(IReadOnlyList<InboxItem> Items, string? Next);

/// <summary>Everything that waits for one person, whatever kind it is.</summary>
public sealed class Inbox(TraceDb db, AccessPolicy access, OrganizationCalendar calendar)
{
    public async Task<InboxPage> List(Actor actor, InboxView view, long? before, int size)
    {
        var me = actor.Id;
        if (view == InboxView.Waiting)
        {
            // shortcut: the 200 most urgent of each kind; page it if someone ever has more waiting.
            var cases = await Rows(Waiting(me).OrderBy(a => a.DueAt).Take(200), me);
            if (actor.Duties.HasFlag(Duty.Security))
                cases.AddRange((await db.Versions.Where(v => v.Safety == Safety.NeedsReview && v.Document.DeletedAt == null && v.UploadedById != me && !db.VersionEditors.Any(e => e.VersionId == v.Id && e.PersonId == me)).OrderBy(v => v.CreatedAt).Take(200)
                    .Select(v => new { v.Id, v.Document.Name, By = db.People.Where(p => p.Id == v.UploadedById).Select(p => p.Name).First(), v.CreatedAt }).ToListAsync())
                    .Select(v => new InboxItem(v.Id, null, InboxKind.Inspection, v.Name, v.By, null, ApprovalState.Open, null, v.CreatedAt)));
            return new([.. cases.OrderBy(c => c.DueAt ?? c.CreatedAt)], null);
        }
        var approvals = view switch
        {
            InboxView.Sent => db.Approvals.Where(a => a.RequesterId == me && a.ClosedAt == null),
            InboxView.Finished => db.Approvals.Where(a => a.RequesterId == me && a.ClosedAt != null || a.Steps.Any(s => s.Seats.Any(x => x.Decisions.Any(d => d.PersonId == me)))),
            _ => actor.Duties.HasFlag(Duty.Records) ? Stuck()
                : actor.Duties.HasFlag(Duty.PlatformAdmin) ? db.Approvals.Where(a => a.State == ApprovalState.Failed) : throw new Fault("duty_required", "此功能需要對應的平台職責，請洽平台管理員。", 403),
        };
        if (before is not null) approvals = approvals.Where(a => a.Number < before);
        var numbers = await approvals.OrderByDescending(a => a.Number).Take(size + 1).Select(a => a.Number).ToListAsync();
        var last = numbers.Count > size ? numbers[size - 1] : (long?)null;
        var rows = await Rows(approvals.Where(a => last == null || a.Number >= last).OrderByDescending(a => a.Number), me);
        return new(rows, last?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The current step is this person's, or one they stand in for, and they have not approved this case yet.</summary>
    IQueryable<Approval> Waiting(Guid me)
    {
        var (absent, signing) = (access.StandsInFor(me, null), access.Signing(me));
        return db.Approvals.Where(a => signing.Any(s => s.Id == a.Id)).Union(access.Deciding(me).Where(a =>
            a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && !x.Decisions.Any(d => d.Verdict == Verdict.Approved && d.Round == s.Round)
                && (x.PersonId == me || absent.Contains(x.PersonId))))
            && !a.Steps.Any(s => s.Order <= a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && x.Decisions.Any(d => d.PersonId == me && d.Verdict == Verdict.Approved && d.Round == s.Round)))));
    }

    /// <summary>Same rule as <see cref="ApprovalStep.Stuck"/>.</summary>
    IQueryable<Approval> Stuck() => db.Approvals.Where(a => a.State == ApprovalState.Failed || a.State == ApprovalState.Open && a.Steps.Any(s => s.Order == a.CurrentStep
        && (s.Seats.Any(x => x.ReplacedById == null && (x.AddedById != null || s.Mode == StepMode.All) && !x.Decisions.Any(d => d.Verdict == Verdict.Approved && d.Round == s.Round)
                && db.People.Any(p => p.Id == x.PersonId && !p.Active))
            || s.Mode == StepMode.Any && !s.Seats.Any(x => x.ReplacedById == null && x.AddedById == null
                && (x.Decisions.Any(d => d.Verdict == Verdict.Approved && d.Round == s.Round) || db.People.Any(p => p.Id == x.PersonId && p.Active))))));

    async Task<List<InboxItem>> Rows(IQueryable<Approval> approvals, Guid me)
    {
        var absent = access.StandsInFor(me, null);
        return [.. (await approvals.AsNoTracking().Select(a => new
        {
            Case = a,
            Document = db.Documents.Where(d => d.Id == a.DocumentId).Select(d => d.Name).First(),
            Requester = db.People.Where(p => p.Id == a.RequesterId).Select(p => p.Name).First(),
            Steps = a.Steps.OrderBy(s => s.Order).Select(s => s.Name).ToList(),
            For = db.People.Where(p => absent.Contains(p.Id) && a.State == ApprovalState.Open && a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && x.PersonId == p.Id)))
                .Select(p => p.Name).FirstOrDefault(),
            Mine = a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && x.PersonId == me)),
        }).ToListAsync()).Select(r => new InboxItem(r.Case.Id, r.Case.Label(calendar), (InboxKind)r.Case.Kind, r.Document, r.Requester, r.Steps[r.Case.CurrentStep - 1],
            r.Case.State, r.Case.DueAt, r.Case.CreatedAt, r.Mine ? null : r.For, r.Case.ClosedAt, r.Steps, r.Case.CurrentStep, r.Case.CompanySignature, ApprovalProblem.Text(r.Case.State, r.Case.Problem)))];
    }
}
