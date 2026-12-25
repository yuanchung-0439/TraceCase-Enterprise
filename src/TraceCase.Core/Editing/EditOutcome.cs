using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Editing;

/// <summary>What inspection decided about work done in the online editor. Joins the caller's unit of work, which holds the document.</summary>
public sealed class EditOutcome(TraceDb db, Notifier notices, OrganizationCalendar calendar)
{
    public static readonly TimeSpan Kept = TimeSpan.FromDays(7);

    /// <summary>Several people's work must not vanish because of one password in it. Returns the files nobody needs any more.</summary>
    public async Task<IReadOnlyList<string>> Blocked(Version version, string reason)
    {
        var uploaded = version.ObjectKey!;
        if (await Of(version) is not { WorkingKey: { } working } session) return [uploaded];
        if (reason != "malware")
        {
            await Hold(session);
            return working == uploaded ? [] : [uploaded];
        }
        (session.State, session.WorkingKey) = (EditState.Done, null);
        await db.EditSeats.Where(s => s.SessionId == session.Id).ExecuteDeleteAsync(); // Nothing more is accepted from it.
        return [.. new[] { uploaded, working }.Distinct()];
    }

    /// <summary>The version is out. A save that came in meanwhile is not part of it, so that content waits for its editors.</summary>
    public async Task Released(Version version, string uploaded)
    {
        if (await Of(version) is not { } session) return;
        session.BaseVersionId = version.Id;
        if (session.WorkingKey != uploaded) await Hold(session);
        else (session.State, session.WorkingKey) = (EditState.Done, null);
    }

    Task<EditSession?> Of(Version version) => db.EditSessions.SingleOrDefaultAsync(s => s.VersionId == version.Id && s.State == EditState.Finishing);

    public async Task Hold(EditSession session)
    {
        (session.State, session.HeldUntil, session.Warned) = (EditState.Held, calendar.Now + Kept, false);
        await Tell(session, NoticeKind.EditHeld);
    }

    public async Task Tell(EditSession session, NoticeKind kind, Guid? except = null)
    {
        foreach (var person in await db.EditSeats.Where(s => s.SessionId == session.Id && s.Changed && s.PersonId != except).Select(s => s.PersonId).Distinct().ToListAsync())
            notices.Tell(person, kind, documentId: session.DocumentId);
    }
}
