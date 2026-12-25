using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;
using TraceCase.Core.Security;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Editing;

/// <summary>The token goes to the editor in a form, never in an address. TokenTtl is when it ends, in milliseconds since 1970.</summary>
public sealed record EditTicket(Guid Seat, string Action, string Token, long TokenTtl);
public sealed record EditorRef(Guid Id, string Name, DateTimeOffset JoinedAt);
/// <summary>
/// Removed lists people who are still in the editor but lost their rights. The pages of the others send them away.
/// Mine is false for held content of others: this person may know until when it blocks the document, not why it was held.
/// </summary>
public sealed record EditingView(EditState State, DateTimeOffset SavedAt, IReadOnlyList<EditorRef> Editors, IReadOnlyList<Guid> Removed,
    string? Reason = null, DateTimeOffset? KeptUntil = null, bool Mine = true);
public enum WorkKind { CheckedOut, Editing, Held }
/// <summary>A document this person has begun to change. With names the others who are in the editor.</summary>
public sealed record WorkView(Guid DocumentId, string Name, WorkKind Kind, DateTimeOffset? Until, IReadOnlyList<string> With);
/// <summary>What the editor may know about the file and the person.</summary>
public sealed record EditFile(EditSession Session, Document Document, Version Base, Person Person);

public sealed class EditingService(TraceDb db, AccessPolicy access, CheckOutService checkOuts, SignIn signIn, EditorClient editor, ObjectStore objects, UploadService uploads, EditOutcome outcome, LevelPolicies policies, AuditLog audit,
    OrganizationCalendar calendar, IConfiguration configuration, ILogger<EditingService> log)
{
    public const long MaxSize = 100 * 1024 * 1024;
    static readonly TimeSpan TokenTime = TimeSpan.FromHours(1);
    /// <summary>Long enough for a page to load, and for the last save to arrive after everyone left.</summary>
    static readonly TimeSpan Settling = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(15);
    static readonly string[] Types = [".docx", ".xlsx", ".pptx"];

    static Fault Refused() => new("edit_token", "這次線上編輯的授權已失效，請重新開啟文件。", 401);

    /// <summary>Why this file cannot be edited online, or null when it can.</summary>
    public static string? Offline(string name, Level level, long size) =>
        !Types.Contains(Path.GetExtension(name).ToLowerInvariant()) ? "線上編輯只支援 DOCX、XLSX 和 PPTX。請改用簽出編輯。"
        : level > Level.L3 ? "L4 以上的文件不能線上編輯。請改用簽出編輯。"
        : size > MaxSize ? "超過 100 MB 的檔案不能線上編輯。請改用簽出編輯。" : null;

    /// <summary>The editor hands over the whole file, so it may not be easier to open than to download.</summary>
    async Task<string?> Closed(string name, Level level, long size) => Offline(name, level, size)
        ?? (await policies.Download(level) == DownloadRule.Approval ? $"{level} 文件要核准才能下載，所以不能線上編輯。請先申請下載，再改用簽出編輯。" : null);

    public async Task<bool> Offered(string name, Level level, long size) => editor.On && await Closed(name, level, size) is null;

    DateTimeOffset Now => DateTimeOffset.FromUnixTimeMilliseconds(calendar.Now.ToUnixTimeMilliseconds());

    public async Task<EditTicket> Join(Guid actor, Guid signInId, Guid documentId)
    {
        if (await access.RoleOn(actor, documentId) is not { } role) throw AccessPolicy.Missing();
        if (role < SpaceRole.Editor) throw AccessPolicy.Forbidden();
        var name = await db.Documents.Where(d => d.Id == documentId).Select(d => d.Name).SingleAsync();
        if (Offline(name, Level.L1, 0) is { } wrong) throw new Fault("offline_only", wrong, 422);
        var page = await editor.Page(Path.GetExtension(name).ToLowerInvariant()); // Before anything is locked.

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {documentId} for update");
        var document = await access.Demand(actor, documentId, DocAction.Edit);
        var session = await db.EditSessions.SingleOrDefaultAsync(s => s.DocumentId == documentId && s.State != EditState.Done && s.State != EditState.Finishing);
        if (session is { State: EditState.Held })
        {
            if (!await TookPart(actor, session.Id)) await checkOuts.DemandEditable(actor, documentId);
            session.State = EditState.Open;
        }
        if (session is null)
        {
            await checkOuts.DemandEditable(actor, documentId);
            if (await checkOuts.Current(documentId) is not null)
                throw new Fault("checked_out", "你已經簽出這份文件。請先上傳新版或歸還，再開始線上編輯。");
            await Lifecycle.DemandInspected(db, documentId, "線上編輯");
            var newest = await db.Versions.Where(v => v.DocumentId == documentId && v.Number == document.CurrentVersion).Select(v => (Guid?)v.Id).SingleOrDefaultAsync() ?? throw AccessPolicy.NotReady();
            db.EditSessions.Add(session = new() { DocumentId = documentId, BaseVersionId = newest, SavedAt = Now });
        }
        var version = await db.Versions.SingleAsync(v => v.Id == session.BaseVersionId);
        var level = LevelRules.Highest(document.Level, version.Level);
        if (await Closed(document.Name, level, version.Size) is { } reason) throw new Fault("offline_only", reason, 422);
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var (now, known) = (calendar.Now, await db.EditSeats.AnyAsync(s => s.SessionId == session.Id && s.PersonId == actor));
        var seat = new EditSeat { SessionId = session.Id, PersonId = actor, SignInId = signInId, TokenHash = Hash(token), JoinedAt = now, SeenAt = now, Until = now + TokenTime };
        db.EditSeats.Add(seat);
        if (!known) audit.Append(new(actor, "document.edit", "ok", document.SpaceId, documentId, session.BaseVersionId, new { level = level.ToString() }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        var source = $"{configuration["Editing:WopiUrl"]?.TrimEnd('/')}/wopi/files/{session.Id}";
        return new(seat.Id, $"{page}?WOPISrc={Uri.EscapeDataString(source)}&lang=zh-TW", token, seat.Until.ToUnixTimeMilliseconds());
    }

    static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    async Task<EditSeat> Seat(string token, Guid sessionId)
    {
        var hash = Hash(token);
        return await db.EditSeats.SingleOrDefaultAsync(s => s.TokenHash == hash && s.SessionId == sessionId) ?? throw Refused();
    }

    /// <summary>Asked for every request, so losing a right or signing out counts at once.</summary>
    /// <remarks>It never extends the sign-in: one save carries the work of everyone. The page reports who is active.</remarks>
    async Task<bool> Able(EditSeat seat, Guid documentId) =>
        seat.Until > calendar.Now && await signIn.Resume(seat.SignInId, false) is not null && await access.RoleOn(seat.PersonId, documentId) >= SpaceRole.Editor;

    IQueryable<EditSeat> Live(Guid sessionId)
    {
        var since = calendar.Now - EditSeat.Present;
        return db.EditSeats.Where(s => s.SessionId == sessionId && !s.Left && s.SeenAt > since);
    }

    public async Task<EditFile> Find(string token, Guid sessionId)
    {
        var seat = await Seat(token, sessionId);
        var session = await db.EditSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
        if (session.State != EditState.Open || !await Able(seat, session.DocumentId)) throw Refused();
        var version = await db.Versions.AsNoTracking().Include(v => v.Document).SingleAsync(v => v.Id == session.BaseVersionId);
        if (await policies.Download(LevelRules.Of(version)) == DownloadRule.Approval) throw Refused();
        return new(session, version.Document, version, await db.People.AsNoTracking().SingleAsync(p => p.Id == seat.PersonId));
    }

    public async Task<Stream> Content(string token, Guid sessionId, CancellationToken stop)
    {
        var file = await Find(token, sessionId);
        return file.Session.WorkingKey is { } key ? await objects.Open(Zone.Q, key, stop) : await objects.Open(file.Base.Zone, file.Base.ObjectKey!, stop);
    }

    /// <summary>
    /// The editor sends everyone's work with the token of one person. When that person lost their rights, it still
    /// counts as long as someone else who may edit is there. Returns the time of the content that is stored now.
    /// </summary>
    public async Task<DateTimeOffset> Save(string token, Guid sessionId, Stream body, DateTimeOffset? knownTime, bool changed, bool closing, CancellationToken stop = default)
    {
        var seat = await Seat(token, sessionId);
        var found = await db.EditSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
        var own = await Able(seat, found.DocumentId);
        if (!own && !await Others()) throw Refused();
        var saved = changed ? await Store() : found.SavedAt;
        if (closing) await Close(sessionId);
        return saved;

        async Task<DateTimeOffset> Store()
        {
            var key = $"edits/{sessionId:n}/{Guid.NewGuid():n}";
            var (sha256, size) = await objects.Write(Zone.Q, key, body, stop);
            string? unused = key;
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(stop);
                await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {found.DocumentId} for update", stop);
                var session = await db.EditSessions.SingleAsync(s => s.Id == sessionId, stop);
                // The answer to the last save got lost, so the editor sends the same content again.
                if (session.WorkingSha256 == sha256) return session.SavedAt;
                if (knownTime is { } known && known != session.SavedAt)
                    throw new Fault("file_changed", "這份文件在別處被改過了，請重新開啟。") { Data = { ["COOLStatusCode"] = 1010 } };
                if (session.State == EditState.Done)
                {
                    // It came after everybody seemed to be gone. It can wait for its editors unless the document went on without it.
                    var current = await db.Versions.Where(v => v.DocumentId == session.DocumentId && v.Number == v.Document.CurrentVersion).Select(v => v.Id).SingleAsync(stop);
                    if (current != session.BaseVersionId || await db.EditSessions.AnyAsync(s => s.DocumentId == session.DocumentId && s.State != EditState.Done, stop)
                        || await db.Versions.Where(v => v.DocumentId == session.DocumentId).AnyAsync(Lifecycle.Uninspected, stop))
                    {
                        audit.Append(new(seat.PersonId, "document.edit.save", "refused", DocumentId: session.DocumentId, VersionId: session.BaseVersionId));
                        await db.SaveChangesAsync(stop);
                        await tx.CommitAsync(stop);
                        throw Refused();
                    }
                    await Authors();
                    await outcome.Hold(session);
                }
                // While a version made from it is being inspected, the last content belongs to that version.
                var before = session.State == EditState.Finishing && await db.Versions.AnyAsync(v => v.Id == session.VersionId && v.ObjectKey == session.WorkingKey, stop) ? null : session.WorkingKey;
                (session.WorkingKey, session.WorkingSha256, session.WorkingSize, session.SavedAt) = (key, sha256, size, Now);
                if (!own) audit.Append(new(seat.PersonId, "document.edit.save", "kept", DocumentId: session.DocumentId, VersionId: session.BaseVersionId));
                await db.SaveChangesAsync(stop);
                await Authors();
                await tx.CommitAsync(stop);
                unused = before;
                return session.SavedAt;
            }
            finally { if (unused is not null) await Drop(unused); }
        }

        // The editor does not say who typed what, and often saves only after everybody has left.
        Task Authors() => db.EditSeats.Where(s => s.SessionId == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Changed, true), stop);

        async Task<bool> Others()
        {
            foreach (var other in await Live(sessionId).Where(s => s.PersonId != seat.PersonId).AsNoTracking().ToListAsync(stop))
                if (await Able(other, found.DocumentId)) return true;
            return false;
        }
    }

    /// <summary>The content that counts is safe already, so a failure here must not look like a failed save.</summary>
    async Task Drop(string key)
    {
        try { await objects.Delete(Zone.Q, key); }
        catch (Exception e) { log.LogWarning(e, "Could not remove the working file {Key}", key); }
    }

    /// <summary>An open page says that it is still there, or that it closes.</summary>
    public async Task Seen(Guid actor, Guid documentId, Guid seatId, bool left)
    {
        var now = calendar.Now;
        // Leaving counts even for someone who just lost the right to be here.
        var seats = await db.EditSeats.Where(s => s.Id == seatId && s.PersonId == actor && db.EditSessions.Any(e => e.Id == s.SessionId && e.DocumentId == documentId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SeenAt, now).SetProperty(x => x.Left, left));
        await access.Demand(actor, documentId, DocAction.Edit);
        if (seats == 0) throw AccessPolicy.Missing();
    }

    Task<bool> TookPart(Guid personId, Guid sessionId) => db.EditSeats.AnyAsync(s => s.SessionId == sessionId && s.PersonId == personId && s.Changed);

    /// <summary>The editor has closed the file. Pages it still knows nothing about may be loading, so those keep it open.</summary>
    async Task Close(Guid sessionId)
    {
        var loaded = calendar.Now - Settling;
        await db.EditSeats.Where(s => s.SessionId == sessionId && s.JoinedAt < loaded).ExecuteUpdateAsync(s => s.SetProperty(x => x.Left, true));
        if (await Live(sessionId).AnyAsync()) return;
        try { await Finish(sessionId); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The content is stored, so the editor must not be told otherwise. Tidy tries again.
            log.LogError(e, "Could not finish editing session {Session}", sessionId);
        }
    }

    /// <summary>Turns the last saved content into one version. Safe to repeat.</summary>
    public async Task Finish(Guid sessionId)
    {
        db.ChangeTracker.Clear();
        string? unused = null;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from edit_sessions where id = {sessionId}) for update");
            var session = await db.EditSessions.SingleAsync(s => s.Id == sessionId);
            if (session.State != EditState.Open) return;
            var last = await db.Versions.SingleOrDefaultAsync(v => v.Id == session.VersionId);
            if (last is { Safety: Safety.Blocked } && last.Sha256 == session.WorkingSha256) session.State = EditState.Held; // Opened, but not corrected.
            else if (session.WorkingKey is not { } key || await db.Versions.AnyAsync(v => v.Id == session.BaseVersionId && v.Sha256 == session.WorkingSha256))
                (session.State, unused, session.WorkingKey) = (EditState.Done, session.WorkingKey, null);
            else
            {
                var editors = await db.EditSeats.Where(s => s.SessionId == sessionId && s.Changed).GroupBy(s => s.PersonId).OrderBy(g => g.Min(s => s.JoinedAt)).Select(g => g.Key).ToListAsync();
                var document = await db.Documents.SingleAsync(d => d.Id == session.DocumentId);
                var version = await uploads.AddVersion(document, editors[0], key, session.WorkingSize, session.WorkingSha256);
                db.AddRange(editors.Select(person => new VersionEditor { VersionId = version.Id, PersonId = person }));
                (session.State, session.VersionId) = (EditState.Finishing, version.Id);
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        if (unused is not null) await Drop(unused);
    }

    /// <summary>Ends sessions everyone has left, and removes held content whose time is up.</summary>
    public async Task Tidy(CancellationToken stop = default)
    {
        var now = calendar.Now;
        var (settled, silent, tomorrow) = (now - Settling, now - Abandoned, now.AddDays(1));
        var ended = await db.EditSessions.Where(s => s.State == EditState.Open
                && !db.EditSeats.Any(x => x.SessionId == s.Id && (x.SeenAt > settled || !x.Left && x.SeenAt > silent))
                && (s.SavedAt <= silent || !db.EditSeats.Any(x => x.SessionId == s.Id && !x.Left)))
            .Select(s => s.Id).ToListAsync(stop);
        foreach (var id in ended)
            try { await Finish(id); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Could not finish editing session {Session}", id); }

        foreach (var id in await db.EditSessions.Where(s => s.State == EditState.Held && (s.HeldUntil <= now || !s.Warned && s.HeldUntil <= tomorrow)).Select(s => s.Id).ToListAsync(stop))
            await End(id, async session =>
            {
                if (session.HeldUntil <= now) return true;
                if (!session.Warned) await outcome.Tell(session, NoticeKind.EditExpiring);
                session.Warned = true;
                return false;
            });
    }

    /// <summary>Drops held content, so that others can go on. Only for those who wrote it, and managers.</summary>
    public async Task GiveUp(Guid actor, Guid documentId)
    {
        await access.Demand(actor, documentId, DocAction.Edit);
        var held = await db.EditSessions.Where(s => s.DocumentId == documentId && s.State == EditState.Held).Select(s => (Guid?)s.Id).SingleOrDefaultAsync() ?? throw AccessPolicy.Missing();
        if (!await TookPart(actor, held)) await access.Demand(actor, documentId, DocAction.Manage);
        await End(held, async session =>
        {
            await outcome.Tell(session, NoticeKind.EditGivenUp, actor);
            audit.Append(new(actor, "document.edit.giveup", "ok", DocumentId: documentId, VersionId: session.VersionId));
            return true;
        });
    }

    async Task End(Guid sessionId, Func<EditSession, Task<bool>> decide)
    {
        db.ChangeTracker.Clear();
        string? unused = null;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from edit_sessions where id = {sessionId}) for update");
            var session = await db.EditSessions.SingleAsync(s => s.Id == sessionId);
            if (session.State != EditState.Held) return; // Someone went on with it just now.
            if (await decide(session)) (session.State, unused, session.WorkingKey) = (EditState.Done, session.WorkingKey, null);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        if (unused is not null) await Drop(unused);
    }

    /// <summary>Null when nobody is editing. Held content is mentioned only to those who wrote it. For people who may edit too.</summary>
    public async Task<EditingView?> Current(Guid me, Guid documentId)
    {
        if (await db.EditSessions.AsNoTracking().SingleOrDefaultAsync(s => s.DocumentId == documentId && (s.State == EditState.Open || s.State == EditState.Held)) is not { } session) return null;
        if (session.State == EditState.Held)
        {
            var mine = await TookPart(me, session.Id);
            var reason = mine ? await db.Versions.Where(v => v.Id == session.VersionId).Select(v => v.Reason).SingleOrDefaultAsync() : null;
            return new(session.State, session.SavedAt, [], [], reason, session.HeldUntil, mine);
        }
        var present = await Live(session.Id).GroupBy(s => s.PersonId).Select(g => new { Id = g.Key, At = g.Min(s => s.JoinedAt) })
            .Join(db.People, s => s.Id, p => p.Id, (s, p) => new EditorRef(p.Id, p.Name, s.At)).ToListAsync();
        List<EditorRef> editors = [];
        List<Guid> removed = [];
        foreach (var person in present.OrderBy(p => p.JoinedAt))
            if (await access.RoleOn(person.Id, documentId) >= SpaceRole.Editor) editors.Add(person);
            else removed.Add(person.Id);
        return new(session.State, session.SavedAt, editors, removed);
    }

    /// <summary>What this person has begun and may still finish, the most urgent first.</summary>
    public async Task<IReadOnlyList<WorkView>> Working(Guid me)
    {
        var (now, since, visible) = (calendar.Now, calendar.Now - EditSeat.Present, await access.Visible(me));
        var sessions = await db.EditSessions.AsNoTracking().Where(s =>
                s.State == EditState.Held && db.EditSeats.Any(x => x.SessionId == s.Id && x.PersonId == me && x.Changed)
                || s.State == EditState.Open && db.EditSeats.Any(x => x.SessionId == s.Id && x.PersonId == me && !x.Left && x.SeenAt > since))
            .Join(visible, s => s.DocumentId, d => d.Id, (s, d) => new
            {
                s.State, s.HeldUntil, d.Id, d.Name,
                With = db.People.Where(p => p.Id != me && db.EditSeats.Any(x => x.SessionId == s.Id && x.PersonId == p.Id && !x.Left && x.SeenAt > since)).OrderBy(p => p.Name).Select(p => p.Name).ToList(),
            }).ToListAsync();
        var held = await db.CheckOuts.AsNoTracking().Where(c => c.PersonId == me && c.Until > now)
            .Join(visible, c => c.DocumentId, d => d.Id, (c, d) => new { d.Id, d.Name, c.Until }).ToListAsync();
        List<WorkView> all =
        [
            .. sessions.Select(s => s.State == EditState.Held ? new WorkView(s.Id, s.Name, WorkKind.Held, s.HeldUntil, []) : new WorkView(s.Id, s.Name, WorkKind.Editing, null, s.With)),
            .. held.Select(c => new WorkView(c.Id, c.Name, WorkKind.CheckedOut, c.Until, [])),
        ];
        List<WorkView> able = [];
        foreach (var work in all.OrderByDescending(w => w.Kind).ThenBy(w => w.Until).ThenBy(w => w.Name))
            if (await access.RoleOn(me, work.DocumentId) >= SpaceRole.Editor) able.Add(work);
        return able;
    }
}
