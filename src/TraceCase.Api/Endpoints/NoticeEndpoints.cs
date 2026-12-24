using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Api.Endpoints;

public sealed record NoticeView(Guid Id, NoticeKind Kind, Guid? ApprovalId, ApprovalKind? About, string? Number, Guid? DocumentId, string? DocumentName, DateTimeOffset At, bool Read);
public sealed record NoticesView(int Unread, IReadOnlyList<NoticeView> Items);
/// <summary>Without ids, everything is marked.</summary>
public sealed record ReadInput(Guid[]? Ids = null);
public sealed record MailInput(MailMode Mode);

static class NoticeEndpoints
{
    public static readonly PathString EventsPath = "/api/events";

    public static void MapNotices(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/inbox", (InboxView? view, string? cursor, int? size, Inbox inbox, HttpContext http) =>
        {
            long? before = null;
            if (!string.IsNullOrEmpty(cursor))
                before = long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new Fault("bad_cursor", "清單位置已失效，請重新整理頁面。", 422);
            return inbox.List(http.Actor(), view ?? InboxView.Waiting, before, Math.Clamp(size ?? 50, 1, 100));
        });
        app.MapGet("/api/notices", async (TraceDb db, OrganizationCalendar calendar, HttpContext http) =>
        {
            var mine = db.Notices.Where(n => n.PersonId == http.PersonId());
            var rows = await mine.OrderByDescending(n => n.Id).Take(50).Select(n => new
            {
                Notice = n,
                Case = db.Approvals.Where(a => a.Id == n.ApprovalId).FirstOrDefault(),
                Document = db.Documents.Where(d => d.Id == (n.DocumentId ?? db.Approvals.Where(a => a.Id == n.ApprovalId).Select(a => (Guid?)a.DocumentId).FirstOrDefault())).Select(d => d.Name).FirstOrDefault(),
            }).AsNoTracking().ToListAsync();
            return new NoticesView(await mine.CountAsync(n => n.ReadAt == null),
                [.. rows.Select(r => new NoticeView(r.Notice.Id, r.Notice.Kind, r.Notice.ApprovalId, r.Case?.Kind, r.Case?.Label(calendar), r.Notice.DocumentId, r.Document, r.Notice.At, r.Notice.ReadAt is not null))]);
        });
        app.MapPost("/api/notices/read", async (ReadInput input, TraceDb db, TimeProvider clock, HttpContext http) =>
        {
            var mine = db.Notices.Where(n => n.PersonId == http.PersonId() && n.ReadAt == null);
            if (input.Ids is { } ids) mine = mine.Where(n => ids.Contains(n.Id));
            await mine.ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, clock.GetUtcNow()));
            return Results.NoContent();
        });
        app.MapPut("/api/me/mail", async (MailInput input, TraceDb db, HttpContext http) =>
        {
            await db.People.Where(p => p.Id == http.PersonId()).ExecuteUpdateAsync(s => s.SetProperty(p => p.MailMode, input.Mode));
            return Results.NoContent();
        });
        app.MapGet(EventsPath, (NoticeFeed feed, IHostApplicationLifetime life, HttpContext http) =>
        {
            // Closes with the server, so a restart does not wait for open pages.
            var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, life.ApplicationStopping);
            http.Response.RegisterForDispose(stop);
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Accel-Buffering"] = "no"; // The proxy must pass each line on at once.
            return TypedResults.ServerSentEvents(feed.Follow(http.PersonId(), stop.Token));
        }).ExcludeFromDescription();
    }
}
