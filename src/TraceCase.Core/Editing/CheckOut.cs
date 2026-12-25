using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Editing;

/// <summary>One person works on a copy elsewhere, so nobody else may change the document meanwhile.</summary>
public sealed class CheckOut
{
    public required Guid DocumentId { get; init; }
    public required Guid PersonId { get; set; }
    public required DateTimeOffset At { get; set; }
    public required DateTimeOffset Until { get; set; }
}

/// <summary>The row stays until someone takes the document next. Its date and the holder's rights decide whether it still counts.</summary>
public sealed class CheckOutService(TraceDb db, AccessPolicy access, Notifier notices, AuditLog audit, OrganizationCalendar calendar, IConfiguration configuration)
{
    public async Task Take(Guid actor, Guid documentId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {documentId} for update");
        var document = await access.Demand(actor, documentId, DocAction.Edit);
        await DemandEditable(actor, documentId);
        await Lifecycle.DemandInspected(db, documentId, "簽出");
        var held = await db.CheckOuts.SingleOrDefaultAsync(c => c.DocumentId == documentId);
        if (held is null) db.CheckOuts.Add(held = new() { DocumentId = documentId, PersonId = actor, At = calendar.Now, Until = default });
        (held.PersonId, held.At, held.Until) = (actor, calendar.Now, calendar.Now.AddHours(configuration.GetValue("Editing:CheckOutHours", 8)));
        audit.Append(new(actor, "document.checkout", "ok", document.SpaceId, documentId, Detail: new { held.Until }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>By the holder, or by a manager when someone forgot.</summary>
    public async Task Release(Guid actor, Guid documentId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {documentId} for update");
        var document = await access.Demand(actor, documentId, DocAction.Edit);
        if (await Current(documentId) is not { } held) return;
        if (held.PersonId != actor)
        {
            await access.Demand(actor, documentId, DocAction.Manage);
            notices.Tell(held.PersonId, NoticeKind.CheckOutEnded, documentId: documentId);
        }
        End(held);
        audit.Append(new(actor, "document.checkin", "ok", document.SpaceId, documentId, Detail: new { of = held.PersonId }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<CheckOut?> Current(Guid documentId)
    {
        var now = calendar.Now;
        var held = await db.CheckOuts.SingleOrDefaultAsync(c => c.DocumentId == documentId && c.Until > now);
        return held is not null && await access.RoleOn(held.PersonId, documentId) >= SpaceRole.Editor ? held : null;
    }

    /// <summary>Whether this person may change the document now. Everything that changes one asks here first.</summary>
    public async Task DemandEditable(Guid actor, Guid documentId)
    {
        await Lifecycle.DemandNotInReview(db, documentId);
        if (await db.EditSessions.AsNoTracking().SingleOrDefaultAsync(s => s.DocumentId == documentId && (s.State == EditState.Open || s.State == EditState.Held)) is { } session)
        {
            if (session.State == EditState.Held)
                throw new Fault("edit_held", $"這份文件有一次線上編輯還沒完成，內容保留到 {calendar.At(session.HeldUntil!.Value):M 月 d 日}。請參與編輯的人先完成，或請空間管理者放棄那次編輯。");
            var since = calendar.Now - EditSeat.Present;
            var names = await db.People.Where(p => db.EditSeats.Any(s => s.SessionId == session.Id && s.PersonId == p.Id && !s.Left && s.SeenAt > since)).OrderBy(p => p.Name).Select(p => p.Name).ToListAsync();
            throw new Fault("editing", $"{(names.Count == 0 ? "這份文件剛剛還有人" : string.Join("、", names) + "正在")}線上編輯。所有人都完成後，才能做這項變更。");
        }
        if (await Current(documentId) is not { } held || held.PersonId == actor) return;
        var name = await db.People.Where(p => p.Id == held.PersonId).Select(p => p.Name).SingleAsync();
        throw new Fault("checked_out", $"{name}正在編輯這份文件，最晚到 {calendar.At(held.Until):M 月 d 日 HH:mm}。請等對方完成，或請空間管理者解除簽出。");
    }

    /// <summary>The work arrived. Joins the caller's unit of work.</summary>
    public async Task Finish(Guid actor, Guid documentId)
    {
        if (await Current(documentId) is { } held && held.PersonId == actor) End(held);
    }

    void End(CheckOut held) => held.Until = calendar.Now;
}
