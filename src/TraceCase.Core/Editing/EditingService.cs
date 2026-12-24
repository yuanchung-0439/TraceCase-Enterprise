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
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Editing;

/// <summary>The token goes to the editor in a form, never in an address. TokenTtl is when it ends, in milliseconds since 1970.</summary>
public sealed record EditTicket(Guid Seat, string Action, string Token, long TokenTtl);
public sealed record EditorRef(Guid Id, string Name, DateTimeOffset JoinedAt);
/// <summary>Removed lists people who are still in the editor but lost their rights. The pages of the others send them away.</summary>
public sealed record EditingView(EditState State, DateTimeOffset SavedAt, IReadOnlyList<EditorRef> Editors, IReadOnlyList<Guid> Removed);
/// <summary>What the editor may know about the file and the person.</summary>
public sealed record EditFile(EditSession Session, Document Document, Version Base, Person Person);

public sealed class EditingService(TraceDb db, AccessPolicy access, CheckOutService checkOuts, SignIn signIn, EditorClient editor, ObjectStore objects, AuditLog audit,
    OrganizationCalendar calendar, IConfiguration configuration, ILogger<EditingService> log)
{
    public const long MaxSize = 100 * 1024 * 1024;
    static readonly TimeSpan TokenTime = TimeSpan.FromHours(1);
    static readonly string[] Types = [".docx", ".xlsx", ".pptx"];

    static Fault Refused() => new("edit_token", "這次線上編輯的授權已失效，請重新開啟文件。", 401);

    /// <summary>Why this file cannot be edited online, or null when it can.</summary>
    public static string? Offline(string name, Level level, long size) =>
        !Types.Contains(Path.GetExtension(name).ToLowerInvariant()) ? "線上編輯只支援 DOCX、XLSX 和 PPTX。請改用簽出編輯。"
        : level > Level.L3 ? "L4 以上的文件不能線上編輯。請改用簽出編輯。"
        : size > MaxSize ? "超過 100 MB 的檔案不能線上編輯。請改用簽出編輯。" : null;

    public bool Offered(string name, Level level, long size) => editor.On && Offline(name, level, size) is null;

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
        var session = await db.EditSessions.SingleOrDefaultAsync(s => s.DocumentId == documentId && s.State == EditState.Open);
        if (session is null)
        {
            await checkOuts.DemandEditable(actor, documentId);
            if (await checkOuts.Current(documentId) is not null)
                throw new Fault("checked_out", "你已經簽出這份文件。請先上傳新版或歸還，再開始線上編輯。");
            if (await db.Versions.AnyAsync(v => v.DocumentId == documentId && (v.Safety == Safety.Checking || v.Safety == Safety.NeedsReview)))
                throw new Fault("version_pending", "上一版還在檢測或等待查核，完成後才能線上編輯。");
            var version = await db.Versions.SingleOrDefaultAsync(v => v.DocumentId == documentId && v.Number == document.CurrentVersion) ?? throw AccessPolicy.NotReady();
            if (Offline(document.Name, LevelRules.Highest(document.Level, version.Level), version.Size) is { } reason) throw new Fault("offline_only", reason, 422);
            db.EditSessions.Add(session = new() { DocumentId = documentId, BaseVersionId = version.Id, SavedAt = Now });
        }
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var (now, known) = (calendar.Now, await db.EditSeats.AnyAsync(s => s.SessionId == session.Id && s.PersonId == actor));
        var seat = new EditSeat { SessionId = session.Id, PersonId = actor, SignInId = signInId, TokenHash = Hash(token), JoinedAt = now, SeenAt = now, Until = now + TokenTime };
        db.EditSeats.Add(seat);
        if (!known) audit.Append(new(actor, "document.edit", "ok", document.SpaceId, documentId, session.BaseVersionId));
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
    async Task<bool> Able(EditSeat seat, Guid documentId, bool active = false) =>
        seat.Until > calendar.Now && await signIn.Resume(seat.SignInId, active) is not null && await access.RoleOn(seat.PersonId, documentId) >= SpaceRole.Editor;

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
    public async Task<DateTimeOffset> Save(string token, Guid sessionId, Stream body, DateTimeOffset? knownTime, bool changed, CancellationToken stop = default)
    {
        var seat = await Seat(token, sessionId);
        var found = await db.EditSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
        var own = await Able(seat, found.DocumentId, changed);
        if (!own && !await Others()) throw Refused();
        if (!changed) return found.SavedAt;

        var key = $"edits/{sessionId:n}/{Guid.NewGuid():n}";
        var (sha256, size) = await objects.Write(Zone.Q, key, body, stop);
        string? unused = key;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(stop);
            await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {found.DocumentId} for update", stop);
            var session = await db.EditSessions.SingleAsync(s => s.Id == sessionId, stop);
            if (session.State != EditState.Open) throw Refused();
            // The answer to the last save got lost, so the editor sends the same content again.
            if (session.WorkingSha256 == sha256) return session.SavedAt;
            if (knownTime is { } known && known != session.SavedAt)
                throw new Fault("file_changed", "這份文件在別處被改過了，請重新開啟。") { Data = { ["COOLStatusCode"] = 1010 } };
            var before = session.WorkingKey;
            (session.WorkingKey, session.WorkingSha256, session.WorkingSize, session.SavedAt) = (key, sha256, size, Now);
            if (own) seat.Changed = true;
            else audit.Append(new(seat.PersonId, "document.edit.save", "kept", DocumentId: session.DocumentId, VersionId: session.BaseVersionId));
            await db.SaveChangesAsync(stop);
            await Live(sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Changed, true), stop);
            await tx.CommitAsync(stop);
            unused = before;
            return session.SavedAt;
        }
        finally { if (unused is not null) await Drop(unused); }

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

    /// <summary>Null when nobody is editing. Only for people who may edit too.</summary>
    public async Task<EditingView?> Current(Guid documentId)
    {
        if (await db.EditSessions.AsNoTracking().SingleOrDefaultAsync(s => s.DocumentId == documentId && s.State == EditState.Open) is not { } session) return null;
        var present = await Live(session.Id).GroupBy(s => s.PersonId).Select(g => new { Id = g.Key, At = g.Min(s => s.JoinedAt) })
            .Join(db.People, s => s.Id, p => p.Id, (s, p) => new EditorRef(p.Id, p.Name, s.At)).ToListAsync();
        List<EditorRef> editors = [];
        List<Guid> removed = [];
        foreach (var person in present.OrderBy(p => p.JoinedAt))
            if (await access.RoleOn(person.Id, documentId) >= SpaceRole.Editor) editors.Add(person);
            else removed.Add(person.Id);
        return new(session.State, session.SavedAt, editors, removed);
    }
}
