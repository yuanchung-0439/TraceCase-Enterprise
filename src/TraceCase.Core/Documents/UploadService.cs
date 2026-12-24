using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Editing;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Documents;

public sealed record UploadInput(Guid SpaceId, string Name, long Size, Guid? FolderId = null, Guid? DocumentId = null, int? BaseVersion = null, Level? Level = null);

public sealed class UploadService(TraceDb db, AccessPolicy access, ObjectStore objects, JobQueue jobs, CheckOutService checkOuts, AuditLog audit, TimeProvider clock)
{
    public const int ChunkSize = ObjectStore.PartSize;
    public const long MaxSize = 5L * 1024 * 1024 * 1024;

    public static int Chunks(long size) => (int)((size + ChunkSize - 1) / ChunkSize);

    public async Task<Upload> Begin(Guid actor, UploadInput input)
    {
        if (input.Size <= 0) throw new Fault("empty_file", "這是空檔案，請確認檔案內容後再上傳。", 422);
        if (input.Size > MaxSize) throw new Fault("too_large", "單一檔案上限為 5 GB。", 413);
        if (input.Level == Level.L5) throw new Fault("l5_not_available", "L5 極機密文件需要雙人核准，此功能尚未開放，請勿上傳。", 422);
        var name = FileNames.Clean(input.Name);
        await CheckTarget(actor, input.SpaceId, input.FolderId, input.DocumentId, input.BaseVersion, name);
        var id = Guid.CreateVersion7();
        var upload = new Upload
        {
            Id = id, OwnerId = actor, SpaceId = input.SpaceId, FolderId = input.FolderId, DocumentId = input.DocumentId, BaseVersion = input.BaseVersion,
            Name = name, Size = input.Size, Chosen = input.Level, CreatedAt = clock.GetUtcNow(),
            StorageId = await objects.Begin(Zone.Q, $"uploads/{id:n}"),
        };
        db.Uploads.Add(upload);
        await db.SaveChangesAsync();
        return upload;
    }

    /// <summary>Run at the start to fail early, and again at the end because hours may have passed.</summary>
    async Task<Document?> CheckTarget(Guid actor, Guid spaceId, Guid? folderId, Guid? documentId, int? baseVersion, string name)
    {
        if (documentId is { } id)
        {
            var document = await access.Demand(actor, id, DocAction.Edit);
            FileNames.SameType(document.Name, name);
            await checkOuts.DemandEditable(actor, id);
            if (await db.Versions.AnyAsync(v => v.DocumentId == id && (v.Safety == Safety.Checking || v.Safety == Safety.NeedsReview)))
                throw new Fault("version_pending", "上一版還在檢測或等待查核，完成後才能上傳新版。");
            if (document.CurrentVersion != baseVersion)
                throw new Fault("version_conflict", "其他人已上傳較新的版本，請先查看最新版再決定是否上傳。");
            return document;
        }
        await access.DemandSpace(actor, spaceId);
        if (folderId is not null && !await db.Folders.AnyAsync(f => f.Id == folderId && f.SpaceId == spaceId))
            throw new Fault("folder_missing", "找不到指定的資料夾。", 422);
        await access.DemandPlace(actor, spaceId, folderId, SpaceRole.Editor);
        var taken = await db.Documents.Where(d => d.SpaceId == spaceId && d.FolderId == folderId && d.DeletedAt == null && d.Name.ToLower() == name.ToLower())
            .Select(d => (Guid?)d.Id).SingleOrDefaultAsync();
        if (taken is not { } existing) return null;
        var visible = await access.Visible(actor).AnyAsync(d => d.Id == existing);
        if (!visible && await Dead().AnyAsync(d => d.Id == existing)) return null;
        throw new Fault("name_exists", "這個位置已有同名文件。可以上傳為新版本，或改用其他檔名。")
        { Data = { ["documentId"] = visible ? existing : null } };
    }

    /// <summary>Nothing in it was ever released or still can be, so it must not keep a name colleagues cannot see.</summary>
    IQueryable<Document> Dead() => db.Documents.Where(d => d.DeletedAt == null && d.CurrentVersion == null
        && !db.Versions.Any(v => v.DocumentId == d.Id && v.Safety != Safety.Blocked));

    public async Task<Upload> Find(Guid actor, Guid id) =>
        await db.Uploads.AsNoTracking().Include(u => u.Parts).SingleOrDefaultAsync(u => u.Id == id && u.OwnerId == actor) ?? throw AccessPolicy.Missing();

    public static long ExpectedLength(Upload upload, int number) =>
        number < 1 || number > Chunks(upload.Size) ? throw SizeMismatch() : Math.Min(ChunkSize, upload.Size - (long)(number - 1) * ChunkSize);

    static Fault SizeMismatch() => new("size_mismatch", "收到的內容與檔案大小不符，請重新上傳這個檔案。", 422);

    public async Task PutChunk(Upload upload, int number, Stream content)
    {
        if (upload.VersionId is not null) throw new Fault("upload_finished", "這個檔案已完成上傳。");
        if (content.Length != ExpectedLength(upload, number)) throw SizeMismatch();
        var etag = await objects.PutPart(Zone.Q, upload.Key, upload.StorageId, number, content);
        await db.Database.ExecuteSqlAsync($"""
            insert into upload_parts (upload_id, number, e_tag) values ({upload.Id}, {number}, {etag})
            on conflict (upload_id, number) do update set e_tag = excluded.e_tag
            """);
    }

    public async Task<Version> Complete(Guid actor, Guid id, string? sha256)
    {
        if (sha256 is not null && !(sha256.Length == 64 && sha256.All(char.IsAsciiHexDigit)))
            throw new Fault("bad_hash", "檔案摘要格式不正確。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        // A repeated request waits here, then finds the finished version.
        var upload = await db.Uploads.FromSql($"select * from uploads where id = {id} and owner_id = {actor} for update").Include(u => u.Parts).SingleOrDefaultAsync()
            ?? throw AccessPolicy.Missing();
        if (upload.VersionId is { } finished) return await db.Versions.Include(v => v.Document).SingleAsync(v => v.Id == finished);
        if (upload.DocumentId is { } target) await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {target} for update");
        var document = await CheckTarget(actor, upload.SpaceId, upload.FolderId, upload.DocumentId, upload.BaseVersion, upload.Name);
        if (upload.Parts.Count != Chunks(upload.Size)) throw SizeMismatch();
        await objects.Complete(Zone.Q, upload.Key, upload.StorageId, upload.Size, upload.Parts.Select(p => (p.Number, p.ETag)));

        var now = clock.GetUtcNow();
        if (document is null)
        {
            // Its uploader finds it in the recycle bin.
            var dead = await Dead().SingleOrDefaultAsync(d => d.SpaceId == upload.SpaceId && d.FolderId == upload.FolderId
                && d.Name.ToLower() == upload.Name.ToLower());
            if (dead is not null)
            {
                dead.DeletedAt = now;
                audit.Append(new(actor, "document.delete", "ok", dead.SpaceId, dead.Id, Detail: new { reason = "blocked" }));
                await db.SaveChangesAsync(); // The unique name must be free before the next row goes in.
            }
            db.Documents.Add(document = new()
            { SpaceId = upload.SpaceId, FolderId = upload.FolderId, Name = upload.Name, ResponsibleId = actor, CreatedAt = now, UpdatedAt = now });
        }
        else await checkOuts.Finish(actor, document.Id);
        var version = await AddVersion(document, actor, upload.Key, upload.Size, sha256, upload.Chosen);
        upload.VersionId = version.Id;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return version;
    }

    /// <summary>The next version from a file in quarantine, on its way to inspection. Joins the caller's unit of work, which holds the document.</summary>
    public async Task<Version> AddVersion(Document document, Guid uploadedBy, string objectKey, long size, string? sha256, Level? chosen = null)
    {
        var now = clock.GetUtcNow();
        document.UpdatedAt = now;
        var version = new Version
        {
            DocumentId = document.Id, Document = document, Size = size, Chosen = chosen, UploadedById = uploadedBy, CreatedAt = now, ObjectKey = objectKey,
            Number = 1 + (await db.Versions.Where(v => v.DocumentId == document.Id).MaxAsync(v => (int?)v.Number) ?? 0),
            Sha256 = sha256?.ToLowerInvariant(), // The sender's claim until Finalize has read the file.
        };
        db.Versions.Add(version);
        jobs.Add(JobKind.Finalize, version.Id);
        audit.Append(new(uploadedBy, "version.upload", "ok", document.SpaceId, document.Id, version.Id, new { document.Name, version.Number, version.Size, chosen = version.Chosen?.ToString() }));
        return version;
    }
}
