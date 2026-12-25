using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Discussion;

public sealed record CommentInput(Guid VersionId, string Body, Guid? ParentId = null, Guid[]? Mentions = null, Guid? AssigneeId = null, DateOnly? DueOn = null);
/// <summary>Replaces everything the author wrote, so leaving out the assignee takes the task back.</summary>
public sealed record CommentEdit(string Body, Guid[]? Mentions = null, Guid? AssigneeId = null, DateOnly? DueOn = null);

/// <summary>Conversations about documents, and the small tasks that come out of them. Neither the audit log nor mail repeats what was said.</summary>
public sealed class CommentService(TraceDb db, AccessPolicy access, Notifier notices, AuditLog audit, OrganizationCalendar calendar)
{
    const int Longest = 2000, MostPeople = 20;

    public async Task<Guid> Add(Guid actor, Guid documentId, CommentInput input)
    {
        var body = Organization.Text(input.Body, "留言", Longest, lines: true);
        await access.Demand(actor, documentId, DocAction.Read);
        if (await access.OnlyDeciding(actor, documentId)) throw new Fault("signers_only_read", "你目前只是這份文件的簽核人，請把意見寫在簽核案件裡。", 403);
        Comment? parent = null;
        if (input.ParentId is { } id)
        {
            parent = await (await access.Comments(actor)).SingleOrDefaultAsync(c => c.Id == id && c.DocumentId == documentId && c.ParentId == null)
                ?? throw new Fault("bad_reply", "找不到要回覆的留言，請重新整理頁面。", 422);
            if (input.AssigneeId is not null || input.DueOn is not null) throw new Fault("bad_task", "回覆不能指派交辦，請另外新增留言。", 422);
        }
        // A thread stays with the version it began on, even after viewers have moved to a newer one.
        else if ((await access.DemandContent(actor, input.VersionId)).DocumentId != documentId) throw AccessPolicy.Missing();
        var comment = new Comment
        { DocumentId = documentId, VersionId = parent?.VersionId ?? input.VersionId, ParentId = parent?.Id, AuthorId = actor, Body = body, At = calendar.Now };
        await Address(comment, input.Mentions, input.AssigneeId, input.DueOn);
        if (parent is not null && parent.AuthorId != actor && !comment.Mentions.Contains(parent.AuthorId) && await CanRead(parent.AuthorId, parent.VersionId))
            notices.Tell(parent.AuthorId, NoticeKind.Replied, documentId: documentId);
        db.Comments.Add(comment);
        await Save(actor, "comment.add", comment);
        return comment.Id;
    }

    public async Task Edit(Guid actor, Guid id, CommentEdit input)
    {
        var body = Organization.Text(input.Body, "留言", Longest, lines: true);
        var comment = await Find(actor, id);
        if (comment.AuthorId != actor) throw AccessPolicy.Forbidden();
        if (comment.ParentId is not null && (input.AssigneeId ?? (object?)input.DueOn) is not null) throw new Fault("bad_task", "回覆不能指派交辦，請另外新增留言。", 422);
        (comment.Body, comment.EditedAt) = (body, calendar.Now);
        await Address(comment, input.Mentions, input.AssigneeId, input.DueOn);
        await Save(actor, "comment.edit", comment);
    }

    public async Task Delete(Guid actor, Guid id)
    {
        var comment = await Find(actor, id);
        if (comment.AuthorId != actor) await access.Demand(actor, comment.DocumentId, DocAction.Manage);
        (comment.Body, comment.Mentions, comment.AssigneeId, comment.DueOn, comment.DeletedAt) = ("", [], null, null, calendar.Now);
        await Save(actor, "comment.delete", comment);
    }

    public async Task Done(Guid actor, Guid id, bool done)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from comments where id = {id} for update"); // Two clicks at once tell the author once.
        var comment = await Find(actor, id);
        if (comment.AssigneeId is null) throw new Fault("bad_task", "這則留言沒有交辦給任何人。", 422);
        if (actor != comment.AssigneeId && actor != comment.AuthorId) await access.Demand(actor, comment.DocumentId, DocAction.Manage);
        if (comment.DoneAt is not null == done) return;
        (comment.DoneAt, comment.DoneById) = (done ? calendar.Now : null, done ? actor : null);
        if (done && actor != comment.AuthorId && await CanRead(comment.AuthorId, comment.VersionId)) notices.Tell(comment.AuthorId, NoticeKind.TaskDone, documentId: comment.DocumentId);
        await Save(actor, done ? "comment.done" : "comment.reopen", comment);
        await tx.CommitAsync();
    }

    /// <summary>Runs every minute on every server. From eight in the morning of the day it is due, each task reminds once.</summary>
    public async Task Remind(CancellationToken stop = default)
    {
        var due = calendar.Local.Hour >= 8 ? calendar.Today : calendar.Today.AddDays(-1);
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var tasks = await db.Comments.FromSql($"""
            select * from comments where assignee_id is not null and done_at is null and reminded_at is null and due_on <= {due}
            order by due_on limit 200 for update skip locked
            """).ToListAsync(stop);
        foreach (var task in tasks)
        {
            task.RemindedAt = calendar.Now;
            if (await CanRead(task.AssigneeId!.Value, task.VersionId)) notices.Tell(task.AssigneeId.Value, NoticeKind.TaskDue, documentId: task.DocumentId);
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
    }

    async Task<Comment> Find(Guid actor, Guid id) =>
        await (await access.Comments(actor)).SingleOrDefaultAsync(c => c.Id == id && c.DeletedAt == null) ?? throw AccessPolicy.Missing();

    async Task<bool> CanRead(Guid person, Guid version) => await (await access.Discussable(person)).AnyAsync(v => v.Id == version);

    /// <summary>Tells the people who were not addressed before. Nobody can be pointed to something they may not open.</summary>
    async Task Address(Comment comment, Guid[]? mentions, Guid? assignee, DateOnly? due)
    {
        mentions = [.. (mentions ?? []).Distinct()];
        if (mentions.Length > MostPeople) throw new Fault("too_many_people", $"一則留言最多提及 {MostPeople} 個人。", 422);
        if (due is not null && assignee is null) throw new Fault("bad_task", "請選擇要交辦給誰，再設定期限。", 422);
        if (due is not null && due != comment.DueOn && due < calendar.Today) throw new Fault("bad_task", "期限不可早於今天。", 422);
        foreach (var person in mentions.Append(assignee ?? comment.AuthorId).Except([comment.AuthorId]))
            if (!await CanRead(person, comment.VersionId))
                throw new Fault("cannot_read", $"{await db.People.Where(p => p.Id == person).Select(p => p.Name).SingleOrDefaultAsync() ?? "對方"}看不到這份文件的這個版本。請先分享文件，再提及或交辦。", 422);
        foreach (var person in mentions.Except(comment.Mentions).Except([comment.AuthorId, assignee ?? comment.AuthorId]))
            notices.Tell(person, NoticeKind.Mentioned, documentId: comment.DocumentId);
        if (assignee != comment.AssigneeId)
        {
            if (assignee is { } person && person != comment.AuthorId) notices.Tell(person, NoticeKind.Assigned, documentId: comment.DocumentId);
            (comment.DoneAt, comment.DoneById) = (null, null);
        }
        if ((assignee, due) != (comment.AssigneeId, comment.DueOn)) comment.RemindedAt = null;
        (comment.Mentions, comment.AssigneeId, comment.DueOn) = (mentions, assignee, due);
    }

    async Task Save(Guid actor, string action, Comment comment)
    {
        var space = await db.Documents.Where(d => d.Id == comment.DocumentId).Select(d => d.SpaceId).SingleAsync();
        audit.Append(new(actor, action, "ok", space, comment.DocumentId, comment.VersionId, new { comment = comment.Id, comment.AssigneeId, comment.DueOn }));
        await db.SaveChangesAsync();
    }
}
