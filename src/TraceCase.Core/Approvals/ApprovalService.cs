using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Approvals;

public sealed record SubmitInput(ApprovalKind Kind, Guid VersionId, string Reason, decimal? Amount = null, JsonElement? Terms = null);

/// <summary>
/// The only place that moves a case. Every change locks the document first, then the case, so two
/// people acting at once are handled one after the other and each sees what the first one did.
/// </summary>
public sealed class ApprovalService(TraceDb db, AccessPolicy access, RouteResolver routes, IEnumerable<IApprovalOutcome> outcomes, JobQueue jobs, Notifier notices, AuditLog audit, OrganizationCalendar calendar)
{
    public static readonly TimeSpan ConfirmationLasts = TimeSpan.FromMinutes(5);

    IApprovalOutcome Outcome(ApprovalKind kind) => outcomes.SingleOrDefault(o => o.Kind == kind)
        ?? throw new Fault("kind_not_available", "這類申請尚未開放。", 422);

    public async Task<IReadOnlyList<ResolvedStep>> Preview(Guid actor, ApprovalKind kind, Guid versionId, decimal? amount)
    {
        var version = await access.DemandContent(actor, versionId);
        return await routes.Resolve(kind, version.Document, LevelRules.Of(version), actor, amount);
    }

    public async Task<Approval> Submit(Guid actor, SubmitInput input)
    {
        var reason = Organization.Text(input.Reason, "申請說明", 1000, lines: true);
        if (input.Amount is < 0 or > 1_000_000_000_000m) throw new Fault("bad_amount", "金額不正確，請重新填寫。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        await Lock(await db.Versions.Where(v => v.Id == input.VersionId).Select(v => (Guid?)v.DocumentId).SingleOrDefaultAsync());
        // A document at its end may be in the bin, and its own rule says who may ask.
        if (input.Kind != ApprovalKind.Destroy) await access.DemandContent(actor, input.VersionId);
        var version = await Tracked(input.VersionId);
        var outcome = Outcome(input.Kind);
        var approval = new Approval
        {
            Kind = input.Kind, DocumentId = version.DocumentId, VersionId = version.Id, Sha256 = version.Sha256 ?? "", RequesterId = actor,
            Reason = reason, Amount = input.Amount, State = ApprovalState.Open, CreatedAt = calendar.Now,
        };
        await outcome.Open(approval, version, input.Terms);
        await outcome.Check(approval, version);
        foreach (var (step, order) in (await routes.Resolve(input.Kind, version.Document, LevelRules.Of(version), actor, input.Amount)).Select((s, i) => (s, i + 1)))
            approval.Steps.Add(new()
            { Order = order, Name = step.Name, Mode = step.Mode, Duty = step.Duty, DueDays = step.DueDays, Seats = [.. step.People.Select(p => new Seat { PersonId = p })] });
        if (approval.State == ApprovalState.Open) await Enter(approval, 1);
        db.Approvals.Add(approval);
        Log(actor, "submit", approval, version, new { kind = approval.Kind.ToString(), approval.Sha256, terms = approval.Terms, steps = approval.Steps.Select(s => new { s.Name, people = s.Seats.Select(x => x.PersonId) }) });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return approval;
    }

    public async Task Approve(Actor actor, Guid id, string? comment)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor.Id, id);
        var said = string.IsNullOrWhiteSpace(comment) ? null : Organization.Text(comment, "意見", 1000, lines: true);
        if (approval.RequesterId != actor.Id && approval.State == ApprovalState.Open
            && approval.Steps.Any(s => s.Order <= approval.CurrentStep && s.Active.Any(x => x.Decisions.Any(d => d.PersonId == actor.Id && d.Verdict == Verdict.Approved && d.Round == s.Round))))
            throw new Fault("already_decided", "你已經核准過這個案件。同一個人不能核准兩次，需要時請轉派給其他人。");
        var seat = await Turn(actor.Id, approval);
        if (!(calendar.Now - actor.Confirmed < ConfirmationLasts))
            throw new Fault("confirm_required", "核准前請再次驗證身分。", 403);
        var outcome = Outcome(approval.Kind);
        if ((version.Sha256 ?? "") != approval.Sha256)
        {
            await Close(approval, version, ApprovalState.Returned);
            Log(actor.Id, "void", approval, version, new { approval.Sha256, found = version.Sha256 });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            throw new Fault("content_changed", "檔案內容和送審時不同，這個案件已失效。請申請人重新送審。");
        }
        await outcome.Check(approval, version);
        var step = approval.Current;
        Decide(approval, step, seat, actor.Id, Verdict.Approved, said);
        if (step.Complete)
        {
            if (approval.Steps.Any(s => s.Order == step.Order + 1)) await Enter(approval, step.Order + 1);
            else await Complete(approval, version);
        }
        Log(actor.Id, "approve", approval, version, new { step = step.Order, onBehalfOf = OnBehalf(seat, actor.Id), approval.Sha256, state = approval.State.ToString() });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>For background work that already holds the document. Null when the case is no longer in this state.</summary>
    internal async Task<Approval?> Working(Guid id, ApprovalState expected)
    {
        await db.Database.ExecuteSqlAsync($"select 1 from approvals where id = {id} for update");
        return await Whole(db.Approvals.Where(a => a.Id == id && a.State == expected)).SingleOrDefaultAsync();
    }

    internal async Task Ready(Approval approval)
    {
        approval.State = ApprovalState.Open;
        await Enter(approval, 1);
    }

    /// <summary>After the last approval, and again after the signature.</summary>
    internal async Task Complete(Approval approval, Version version)
    {
        (approval.State, approval.DueAt) = (await Outcome(approval.Kind).Apply(approval, version), null);
        if (approval.State != ApprovalState.Done) return;
        approval.ClosedAt = calendar.Now;
        notices.Tell(approval.RequesterId, NoticeKind.Finished, approval.Id);
    }

    internal async Task Refuse(Approval approval, Version version, string problem)
    {
        approval.Problem = problem;
        await Close(approval, version, ApprovalState.Returned);
        Log(null, "refuse", approval, version, new { problem });
    }

    internal async Task Fail(Approval approval, Version version, string problem, object? found = null)
    {
        (approval.State, approval.Problem, approval.StuckAt) = (ApprovalState.Failed, problem, calendar.Now);
        foreach (var person in await notices.With(Duty.PlatformAdmin)) notices.Tell(person, NoticeKind.Stuck, approval.Id);
        Log(null, "fail", approval, version, new { problem, found });
    }

    /// <summary>For administrators, once the cause is gone. Everybody's approval still counts.</summary>
    public async Task Retry(Guid actor, Guid id)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        if (approval.State != ApprovalState.Failed) throw Closed();
        var next = approval.Kind == ApprovalKind.LowerLevel ? JobKind.Relocate : approval.Kind == ApprovalKind.Destroy ? JobKind.Destroy : approval.Rendition is null ? JobKind.Render : JobKind.Seal;
        (approval.State, approval.Problem, approval.StuckAt) = (next == JobKind.Render ? ApprovalState.Preparing : ApprovalState.Signing, null, null);
        // People who sign themselves simply go on. There is no work of the platform to repeat.
        if (next != JobKind.Seal || approval.CompanySignature) jobs.Add(next, version.Id, approval.Id);
        Log(actor, "retry", approval, version);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>For administrators, when trying again cannot help. The requester may have left, and the document must not stay locked.</summary>
    public async Task GiveUp(Guid actor, Guid id, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        var why = Organization.Text(note, "結束原因", 1000, lines: true);
        if (approval.State != ApprovalState.Failed) throw Closed();
        DemandUndone(version);
        await Close(approval, version, ApprovalState.Returned);
        Log(actor, "close", approval, version, new { approval.Problem, note = why });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>To an earlier step, or to the requester when no step is given.</summary>
    public async Task Return(Guid actor, Guid id, int? toStep, string comment)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        var seat = await Turn(actor, approval);
        var said = Organization.Text(comment, "退回原因", 1000, lines: true);
        if (toStep is { } to && (to < 1 || to >= approval.CurrentStep)) throw new Fault("bad_step", "只能退回到前面的關卡。", 422);
        var from = approval.Current;
        Decide(approval, from, seat, actor, Verdict.Returned, said);
        if (toStep is { } target)
        {
            foreach (var step in approval.Steps.Where(s => s.Order >= target)) step.Round++;
            await Enter(approval, target);
        }
        else await Close(approval, version, ApprovalState.Returned);
        Log(actor, "return", approval, version, new { step = from.Order, toStep, onBehalfOf = OnBehalf(seat, actor) });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task Withdraw(Guid actor, Guid id)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        if (approval.RequesterId != actor) throw new Fault("requester_only", "只有申請人可以撤回。", 403);
        DemandUndone(version);
        if (!CanWithdraw(approval)) throw Closed();
        await Close(approval, version, ApprovalState.Withdrawn);
        Log(actor, "withdraw", approval, version);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Once a document is being destroyed, stopping would leave files behind and no certificate.</summary>
    static void DemandUndone(Version version)
    {
        if (version.Document.DestroyedAt is not null) throw new Fault("destruction_started", "銷毀已經開始，不能撤回或結束，只能由平台管理員重試到完成。");
    }

    /// <summary>While the platform itself works there is nothing to stop. Waiting for a person is different.</summary>
    static bool CanWithdraw(Approval approval) => approval.State is ApprovalState.Preparing or ApprovalState.Open or ApprovalState.Failed || approval is { State: ApprovalState.Signing, NextSigner: not null };

    public async Task Transfer(Guid actor, Guid id, Guid to, string comment)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        await Replace(actor, approval, version, approval.Current, await Turn(actor, approval), to, Organization.Text(comment, "轉派原因", 1000, lines: true), "transfer");
        await tx.CommitAsync();
    }

    public async Task AddSigner(Guid actor, Guid id, Guid person)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await Load(actor, id);
        await Turn(actor, approval);
        await DemandCandidate(approval, null, person);
        var seat = new Seat { StepId = approval.Current.Id, PersonId = person, AddedById = actor };
        approval.Current.Seats.Add(seat);
        db.Seats.Add(seat);
        await TellSigners(approval, [person]);
        Log(actor, "add", approval, version, new { step = approval.CurrentStep, person });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>For records staff, when a signer has left or cannot act.</summary>
    public async Task Reassign(Guid actor, Guid seatId, Guid to, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = await db.Approvals.Where(a => a.Steps.Any(s => s.Seats.Any(x => x.Id == seatId))).Select(a => (Guid?)a.Id).SingleOrDefaultAsync() ?? throw AccessPolicy.Missing();
        var (approval, version) = await Load(actor, id);
        if (approval.RequesterId == actor) throw Self();
        if (to == actor) throw new Fault("self_change", "不可把案件改派給自己，請由另一位文管人員處理。", 403);
        var step = approval.Steps.Single(s => s.Seats.Any(x => x.Id == seatId));
        var seat = step.Seats.Single(x => x.Id == seatId);
        if (!CanReassign(approval, step, seat)) throw new Fault("seat_closed", "這個位置已經簽核、改派或結案，不能再改派。");
        await Replace(actor, approval, version, step, seat, to, Organization.Text(note, "改派原因", 1000, lines: true), "reassign");
        await tx.CommitAsync();
    }

    public static bool CanReassign(Approval approval, ApprovalStep step, Seat seat) =>
        approval.State is ApprovalState.Preparing or ApprovalState.Open && step.Order >= approval.CurrentStep && seat.ReplacedById is null && !step.Approved(seat);

    /// <summary>What the page may offer. Every action is checked again when it is used.</summary>
    public async Task<IReadOnlyList<string>> Actions(Actor actor, Approval approval)
    {
        List<string> actions = [];
        var begun = approval.Kind == ApprovalKind.Destroy && await db.Documents.AnyAsync(d => d.Id == approval.DocumentId && d.DestroyedAt != null);
        if (approval.State == ApprovalState.Failed && actor.Duties.HasFlag(Duty.PlatformAdmin)) actions.AddRange(begun ? ["retry"] : ["retry", "close"]);
        if (approval.State == ApprovalState.Signing && approval.NextSigner is { CheckKey: null } next && next.PersonId == actor.Id) actions.AddRange(["sign", "decline"]);
        if (approval.RequesterId == actor.Id) return CanWithdraw(approval) && !begun ? ["withdraw", .. actions] : await HasLink(approval) ? ["link", .. actions] : actions;
        if (approval.State == ApprovalState.Open && await Waiting(actor.Id, approval) is not null) actions.AddRange(["approve", "return", "transfer", "add"]);
        if (actor.Duties.HasFlag(Duty.Records) && approval.Steps.Any(s => s.Seats.Any(x => CanReassign(approval, s, x)))) actions.Add("reassign");
        return actions;
    }

    /// <summary>For reading. Hides the case from everyone who has nothing to do with it.</summary>
    public async Task<Approval> Find(Guid actor, Guid id)
    {
        await DemandInvolved(actor, id);
        return await Whole(db.Approvals.AsNoTracking().Where(a => a.Id == id)).SingleAsync();
    }

    async Task DemandInvolved(Guid actor, Guid id)
    {
        if (await access.Cases(actor).AnyAsync(a => a.Id == id)) return;
        var document = await db.Approvals.Where(a => a.Id == id).Select(a => (Guid?)a.DocumentId).SingleOrDefaultAsync();
        if (document is not { } about || !(await access.RoleOn(actor, about) >= SpaceRole.Editor)) throw AccessPolicy.Missing();
    }

    internal static IQueryable<Approval> Whole(IQueryable<Approval> approvals) =>
        approvals.Include(a => a.Rendition).Include(a => a.Signatures.OrderBy(s => s.Order)).Include(a => a.Steps.OrderBy(s => s.Order)).ThenInclude(s => s.Seats).ThenInclude(s => s.Decisions).AsSplitQuery();

    internal async Task<(Approval, Version)> Load(Guid actor, Guid id)
    {
        await Lock(await db.Approvals.Where(a => a.Id == id).Select(a => (Guid?)a.DocumentId).SingleOrDefaultAsync());
        await db.Database.ExecuteSqlAsync($"select 1 from approvals where id = {id} for update");
        await DemandInvolved(actor, id);
        var approval = await Whole(db.Approvals.Where(a => a.Id == id)).SingleAsync();
        return (approval, await Tracked(approval.VersionId));
    }

    async Task Lock(Guid? document)
    {
        if (document is null) throw AccessPolicy.Missing();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {document} for update");
    }

    Task<Version> Tracked(Guid id) => db.Versions.Include(v => v.Document).SingleAsync(v => v.Id == id);

    static Fault Self() => new("self_approval", "不能簽核或改派自己送出的案件。", 403);
    static Fault Closed() => new("case_closed", "這個案件已經結束或正在處理，不能執行這個動作。");

    /// <summary>The seat this person may decide for now: their own, or one they stand in for today.</summary>
    async Task<Seat> Turn(Guid actor, Approval approval)
    {
        if (approval.RequesterId == actor) throw Self();
        if (approval.State != ApprovalState.Open) throw Closed();
        return await Waiting(actor, approval) ?? throw new Fault("not_your_turn", "目前這一關不是由你簽核，或已經有人完成。請重新整理頁面。");
    }

    async Task<Seat?> Waiting(Guid actor, Approval approval)
    {
        var step = approval.Current;
        var waiting = step.Active.Where(s => !step.Approved(s)).ToList();
        if (waiting.Find(s => s.PersonId == actor) is { } own) return own;
        var absent = await access.StandsInFor(actor, step.Duty).ToListAsync();
        return waiting.Find(s => absent.Contains(s.PersonId));
    }

    /// <summary>Not the requester, nobody already in the case, and for a duty step only someone with that duty.</summary>
    async Task DemandCandidate(Approval approval, Duty? duty, Guid person)
    {
        var taken = person == approval.RequesterId || approval.Steps.Any(s => s.Active.Any(x => x.PersonId == person || x.Decisions.Any(d => d.PersonId == person && d.Verdict == Verdict.Approved && d.Round == s.Round)));
        if (taken || !await db.People.AnyAsync(p => p.Id == person && p.Active && (duty == null || (p.Duties & duty) != 0)))
            throw new Fault("bad_signer", "不能選這個人。請選擇使用中、不是申請人、也不在這個案件其他關卡的人員；職責關卡只能交給有相同職責的人。", 422);
    }

    async Task Replace(Guid actor, Approval approval, Version version, ApprovalStep step, Seat seat, Guid to, string comment, string action)
    {
        await DemandCandidate(approval, step.Duty, to);
        var next = new Seat { StepId = step.Id, PersonId = to, AddedById = seat.AddedById };
        Decide(approval, step, seat, actor, Verdict.Transferred, comment);
        seat.ReplacedById = next.Id;
        approval.StuckAt = null;
        if (step.Order == approval.CurrentStep) await TellSigners(approval, [to]);
        step.Seats.Add(next);
        db.Seats.Add(next);
        Log(actor, action, approval, version, new { step = step.Order, from = seat.PersonId, to });
        await db.SaveChangesAsync();
    }

    static Guid? OnBehalf(Seat seat, Guid actor) => seat.PersonId == actor ? null : seat.PersonId;

    void Decide(Approval approval, ApprovalStep step, Seat seat, Guid actor, Verdict verdict, string? comment)
    {
        var decision = new Decision
        {
            SeatId = seat.Id, PersonId = actor, OnBehalfOfId = OnBehalf(seat, actor), Verdict = verdict, Round = step.Round,
            Comment = comment, Sha256 = approval.Rendition?.Sha256 ?? approval.Sha256, At = calendar.Now,
        };
        seat.Decisions.Add(decision);
        db.Decisions.Add(decision); // Its key is already set, so without this it would be taken for an existing row.
    }

    async Task Enter(Approval approval, int step)
    {
        approval.CurrentStep = step;
        approval.DueAt = calendar.Due(approval.Current.DueDays);
        (approval.RemindedAt, approval.EscalatedAt, approval.StuckAt) = (null, null, null);
        await TellSigners(approval, [.. approval.Current.Active.Where(s => !approval.Current.Approved(s)).Select(s => s.PersonId)]);
    }

    /// <summary>Also tells whoever stands in for them today.</summary>
    async Task TellSigners(Approval approval, Guid[] people)
    {
        var (today, duty) = (calendar.Today, approval.Current.Duty);
        var standIns = await db.Delegations.Where(d => people.Contains(d.PersonId) && d.From <= today && d.To >= today && d.DelegateId != approval.RequesterId
            && (duty == null || db.People.Any(p => p.Id == d.DelegateId && (p.Duties & duty) != 0))).Select(d => d.DelegateId).ToListAsync();
        foreach (var person in people.Union(standIns)) notices.Tell(person, NoticeKind.YourTurn, approval.Id);
    }

    internal async Task Close(Approval approval, Version version, ApprovalState state)
    {
        await Outcome(approval.Kind).Close(approval, version);
        (approval.State, approval.DueAt, approval.ClosedAt) = (state, null, calendar.Now);
        if (state == ApprovalState.Returned) notices.Tell(approval.RequesterId, NoticeKind.Returned, approval.Id);
    }

    async Task<bool> HasLink(Approval approval) => approval is { Kind: ApprovalKind.External, State: ApprovalState.Done }
        && await db.ExternalLinks.AnyAsync(l => l.ApprovalId == approval.Id && l.RevokedAt == null && l.ExpiresAt > calendar.Now && l.Downloads < l.MaxDownloads);

    internal void Log(Guid? actor, string action, Approval approval, Version version, object? detail = null) =>
        audit.Append(new(actor, "approval." + action, "ok", version.Document.SpaceId, version.DocumentId, version.Id, new { approval = approval.Id, detail }));
}
