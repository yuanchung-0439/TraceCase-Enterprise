using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Discussion;

namespace TraceCase.Api.Endpoints;

public sealed record DoneInput(bool Done);
public sealed record CommentId(Guid Id);
public sealed record CommentView(Guid Id, int Version, PersonRef Author, string Body, IReadOnlyList<PersonRef> Mentions, PersonRef? Assignee, DateOnly? DueOn,
    DateTimeOffset? DoneAt, string? DoneBy, DateTimeOffset At, DateTimeOffset? EditedAt, bool Deleted, bool CanEdit, bool CanDelete, bool CanFinish, IReadOnlyList<CommentView> Replies);
public sealed record CommentsView(bool CanComment, IReadOnlyList<CommentView> Items);
/// <summary>Person is the other side: who gave the task, or who has it.</summary>
public sealed record TaskView(Guid Id, Guid DocumentId, string DocumentName, string Body, string Person, DateOnly? DueOn, DateTimeOffset At);
public sealed record TasksView(IReadOnlyList<TaskView> Mine, IReadOnlyList<TaskView> Given);

static class CommentEndpoints
{
    public static void MapComments(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/documents/{id:guid}/comments", async (Guid id, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            var me = http.PersonId();
            await access.Demand(me, id, DocAction.Read);
            var manages = await access.RoleOn(me, id) == SpaceRole.Manager;
            // shortcut: the newest 500; page it if a document ever gathers more.
            var rows = await (await access.Comments(me)).Where(c => c.DocumentId == id).OrderByDescending(c => c.Id).Take(500)
                .Select(c => new { Comment = c, c.Version.Number }).AsNoTracking().ToListAsync();
            var ids = rows.SelectMany(r => r.Comment.Mentions.Append(r.Comment.AuthorId).Append(r.Comment.AssigneeId ?? r.Comment.AuthorId).Append(r.Comment.DoneById ?? r.Comment.AuthorId)).Distinct().ToArray();
            var names = await db.People.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => new PersonRef(p.Id, p.Name));
            var replies = rows.Where(r => r.Comment is { ParentId: not null, DeletedAt: null }).ToLookup(r => r.Comment.ParentId);
            CommentView View(Comment c, int number)
            {
                var open = c.DeletedAt is null;
                return new(c.Id, number, names[c.AuthorId], c.Body, [.. c.Mentions.Select(m => names[m])], c.AssigneeId is { } a ? names[a] : null, c.DueOn,
                    c.DoneAt, c.DoneById is { } d ? names[d].Name : null, c.At, c.EditedAt, !open, open && c.AuthorId == me, open && (c.AuthorId == me || manages),
                    c.AssigneeId is not null && (c.AssigneeId == me || c.AuthorId == me || manages),
                    [.. replies[c.Id].OrderBy(r => r.Comment.Id).Select(r => View(r.Comment, r.Number))]);
            }
            return new CommentsView(!await access.OnlyDeciding(me, id),
                [.. rows.Where(r => r.Comment.ParentId is null && (r.Comment.DeletedAt is null || replies.Contains(r.Comment.Id))).OrderBy(r => r.Comment.Id).Select(r => View(r.Comment, r.Number))]);
        });
        app.MapPost("/api/documents/{id:guid}/comments", async (Guid id, CommentInput input, CommentService comments, HttpContext http) =>
            new CommentId(await comments.Add(http.PersonId(), id, input)));
        app.MapPatch("/api/comments/{id:guid}", async (Guid id, CommentEdit input, CommentService comments, HttpContext http) =>
        {
            await comments.Edit(http.PersonId(), id, input);
            return Results.NoContent();
        });
        app.MapDelete("/api/comments/{id:guid}", async (Guid id, CommentService comments, HttpContext http) =>
        {
            await comments.Delete(http.PersonId(), id);
            return Results.NoContent();
        });
        app.MapPut("/api/comments/{id:guid}/done", async (Guid id, DoneInput input, CommentService comments, HttpContext http) =>
        {
            await comments.Done(http.PersonId(), id, input.Done);
            return Results.NoContent();
        });
        app.MapGet("/api/tasks", async (TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            var me = http.PersonId();
            // shortcut: the 100 most urgent of each; page it if someone ever has more open.
            async Task<List<TaskView>> Open(IQueryable<Comment> tasks, bool mine) => await tasks.Where(c => c.DoneAt == null).OrderBy(c => c.DueOn == null).ThenBy(c => c.DueOn).ThenBy(c => c.Id).Take(100)
                .Select(c => new TaskView(c.Id, c.DocumentId, c.Document.Name, c.Body, db.People.Where(p => p.Id == (mine ? c.AuthorId : c.AssigneeId)).Select(p => p.Name).First(), c.DueOn, c.At)).ToListAsync();
            var readable = await access.Comments(me);
            return new TasksView(await Open(readable.Where(c => c.AssigneeId == me), true), await Open(readable.Where(c => c.AssigneeId != null && c.AssigneeId != me && c.AuthorId == me), false));
        });
    }
}
