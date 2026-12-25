using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Spaces;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Import;

/// <summary>Conflicts stop everything before the first change. A problem leaves out one document.</summary>
public sealed record ImportResult(IReadOnlyList<string> Conflicts, IReadOnlyList<string> Problems, int People, int Documents, long Events);

/// <summary>
/// Brings one package from the old platform in. Every document goes to its owner's personal space and to nobody else.
/// Safe to stop and to run again: each document is one transaction, and what is already there is passed over.
/// </summary>
public sealed class Importer(TraceDb db, JobQueue jobs, ObjectStore objects, SpaceService spaces, Handovers handovers, AuditLog audit, AuditChain chain, RequestInfo request, Policy policy, OrganizationCalendar calendar)
{
    const int EventBatch = 5000;

    /// <summary>People and departments that exist on both sides are joined only by name, so a command from the rehearsal cannot join a newcomer.</summary>
    public async Task<ImportResult> Run(string folder, string digest, string login, bool dryRun, IEnumerable<string>? samePeople = null, IEnumerable<string>? sameDepartments = null, Action<string>? say = null, CancellationToken stop = default)
    {
        login = SignIn.Normalize(login);
        var actor = await db.People.AsNoTracking().SingleOrDefaultAsync(p => p.Login == login && p.Active, stop);
        if (actor is null || !actor.Duties.HasFlag(Duty.PlatformAdmin)) throw new Fault("duty_required", "匯入要由啟用中的平台管理員執行。", 403);
        var package = new Package(folder, digest);
        await db.Database.OpenConnectionAsync(stop); // Holds the lock, which belongs to the connection.
        try
        {
            if (!(await db.Database.SqlQuery<bool>($"""select pg_try_advisory_lock({Locks.Import}) as "Value" """).ToListAsync(stop)).Single())
                throw new Fault("import_running", "另一個匯入正在進行，請等它結束。");
            var (matches, conflicts) = await Match(package, [.. (samePeople ?? []).Select(SignIn.Normalize)], [.. (sameDepartments ?? []).Select(Code)], stop);
            if (conflicts.Count > 0) return new(conflicts, [], 0, 0, 0);
            var known = (await db.Documents.Select(d => d.Id).ToListAsync(stop)).ToHashSet();
            var waiting = package.Documents.Where(d => !known.Contains(package.IdOf("document", d.Id))).ToList();
            var fresh = matches.Values.Count(m => m.New);
            if (dryRun) return new([], [], fresh, waiting.Count, package.Events().Count());

            await Organize(package, matches, actor.Id, stop);
            List<string> problems = [.. await Newer(package, known, stop)];
            var done = 0;
            foreach (var document in waiting)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    await Bring(package, document, matches[SignIn.Normalize(document.Owner)].Id, actor.Id, stop);
                    if (++done % 100 == 0) say?.Invoke($"已匯入 {done}/{waiting.Count} 份文件");
                }
                catch (Exception e) when (e is Fault or IOException or UnauthorizedAccessException)
                {
                    db.ChangeTracker.Clear();
                    problems.Add($"「{document.Name}」（舊編號 {document.Id}）沒有匯入：{(e is Fault ? e.Message : "找不到或無法讀取檔案內容。")}");
                }
            }
            await HandOver(package, waiting, matches, stop);
            var events = await History(package, matches, say, stop);
            foreach (var (name, content) in package.Evidence)
                await objects.PutLocked($"imported/{package.Digest[..16]}/{name}", content, calendar.Now.AddDays(chain.LockDays), stop);
            audit.Append(new(actor.Id, "import.finish", problems.Count == 0 ? "ok" : "partial", Detail: new { package = package.Digest, people = fresh, documents = done, events, problems = problems.Count }));
            await db.SaveChangesAsync(stop);
            return new([], problems, fresh, done, events);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"select pg_advisory_unlock({Locks.Import})", CancellationToken.None);
            await db.Database.CloseConnectionAsync();
        }
    }

    sealed record Account(Guid Id, bool New);

    /// <summary>Who each old account is here. A wrong answer would show one person's files to another, so doubt stops the import.</summary>
    async Task<(Dictionary<string, Account> People, List<string> Conflicts)> Match(Package package, HashSet<string> samePeople, HashSet<string> sameDepartments, CancellationToken stop)
    {
        Dictionary<string, Account> matches = [];
        List<string> conflicts = [];
        var people = await db.People.AsNoTracking().ToListAsync(stop);
        var logins = people.ToDictionary(p => p.Login);
        var subjects = people.Where(p => p.Subject is not null).ToDictionary(p => (p.Issuer, p.Subject));
        foreach (var same in package.People.GroupBy(p => SignIn.Normalize(p.Login)))
        {
            if (same.Count() > 1)
            {
                conflicts.Add($"舊平台有 {same.Count()} 個帳號只差大小寫：{string.Join("、", same.Select(p => p.Login))}。請先在舊平台確認是不是同一人。");
                continue;
            }
            var (old, id) = (same.Single(), package.IdOf("person", same.Key));
            if (old.Subject is { } subject && subjects.TryGetValue((subject.Issuer, subject.Sub), out var known)) matches[same.Key] = new(known.Id, false);
            else if (!logins.TryGetValue(same.Key, out var here)) matches[same.Key] = new(id, true);
            else if (here.Id == id || here.Subject is null && old.Subject is null && samePeople.Contains(same.Key)) matches[same.Key] = new(here.Id, false);
            else if (here.Subject is not null || old.Subject is not null) conflicts.Add($"帳號 {old.Login} 兩邊都有，但登入身分不同，無法合併。請先改掉其中一個帳號。");
            else conflicts.Add($"帳號 {old.Login} 兩邊都有：舊平台是「{old.Name}」，這裡是「{here.Name}」。確認是同一人後，把 {same.Key} 加進 --same-people 再執行。");
        }
        foreach (var owner in package.Documents.Select(d => d.Owner).Distinct().Where(o => !package.People.Any(p => p.Login == o)))
            conflicts.Add($"文件擁有者 {owner} 不在帳號清單裡。");
        var codes = await db.Departments.AsNoTracking().ToDictionaryAsync(d => d.Code, stop);
        foreach (var same in package.Departments.GroupBy(d => Code(d.Code)))
            if (same.Count() > 1) conflicts.Add($"舊平台有 {same.Count()} 個部門代碼只差大小寫：{string.Join("、", same.Select(d => d.Code))}。");
            else if (codes.TryGetValue(same.Key, out var here) && here.Id != package.IdOf("department", same.Key) && !sameDepartments.Contains(same.Key))
                conflicts.Add($"部門 {same.Key} 兩邊都有：舊平台是「{same.Single().Name}」，這裡是「{here.Name}」。確認是同一部門後，把 {same.Key} 加進 --same-departments 再執行。");
        return (matches, conflicts);
    }

    static string Code(string code) => Organization.Text(code, "部門代碼", 40).ToUpperInvariant();

    /// <summary>New people get their department and nothing else: no password, no duty. Those who are already here stay as they are.</summary>
    async Task Organize(Package package, Dictionary<string, Account> matches, Guid actor, CancellationToken stop)
    {
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var departments = await db.Departments.ToDictionaryAsync(d => d.Code, d => d.Id, stop);
        foreach (var old in package.Departments)
        {
            var code = Code(old.Code);
            if (departments.ContainsKey(code)) continue;
            db.Departments.Add(new() { Id = departments[code] = package.IdOf("department", code), Code = code, Name = Organization.Text(old.Name, "部門名稱") });
        }
        foreach (var old in package.People)
        {
            var login = SignIn.Normalize(old.Login);
            if (matches[login] is not { New: true } match) continue;
            var person = new Person
            { Id = match.Id, Login = login, Name = Organization.Text(old.Name, "姓名"), Active = old.Active, Issuer = old.Subject?.Issuer, Subject = old.Subject?.Sub, UpdatedAt = calendar.Now };
            if (old.Unit is { } unit) person.Positions.Add(new() { DepartmentId = departments[Code(unit)], IsManager = old.Role == "manager", Kind = PositionKind.Primary, From = calendar.Today });
            db.People.Add(person);
            audit.Append(new(actor, "import.person", "ok", Detail: new { person = match.Id, old.Role }));
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
        db.ChangeTracker.Clear();
        foreach (var owner in package.Documents.Select(d => matches[SignIn.Normalize(d.Owner)].Id).Distinct()) await spaces.EnsurePersonal(owner);
    }

    /// <summary>A document that got another version on the old platform after the first import. Nothing here is replaced.</summary>
    async Task<List<string>> Newer(Package package, HashSet<Guid> known, CancellationToken stop)
    {
        var old = package.Documents.Where(d => known.Contains(package.IdOf("document", d.Id))).ToList();
        var ids = old.SelectMany(d => d.Versions.Select(v => package.IdOf("version", $"{d.Id}/{v.Number}"))).ToArray();
        var here = (await db.Versions.Where(v => ids.Contains(v.Id)).Select(v => v.Id).ToListAsync(stop)).ToHashSet();
        return [.. old.Where(d => d.Versions.Any(v => !here.Contains(package.IdOf("version", $"{d.Id}/{v.Number}"))))
            .Select(d => $"「{d.Name}」（舊編號 {d.Id}）上次匯入後又有新版本，沒有帶入。請由擁有者自行上傳新版。")];
    }

    /// <summary>First the files, each compared with its digest, then the rows. A file without rows is written again next time.</summary>
    async Task Bring(Package package, OldDocument old, Guid owner, Guid actor, CancellationToken stop)
    {
        var id = package.IdOf("document", old.Id);
        List<Version> versions = [];
        foreach (var v in old.Versions.OrderBy(v => v.Number))
        {
            var version = package.IdOf("version", $"{old.Id}/{v.Number}");
            var key = $"versions/{version:n}";
            await using (var content = package.Open(v))
                if (await objects.Write(ObjectStore.ZoneOf(v.Level), key, content, stop) != (v.Sha256, v.Size))
                {
                    await objects.Delete(ObjectStore.ZoneOf(v.Level), key);
                    throw new Fault("altered", $"第 {v.Number} 版的內容和摘要不符。");
                }
            versions.Add(new()
            {
                Id = version, DocumentId = id, Number = v.Number, Sha256 = v.Sha256, Size = v.Size, Level = v.Level, Safety = Safety.Available, ObjectKey = key, UploadedById = owner,
                CreatedAt = v.At?.ToUniversalTime() ?? calendar.Now, Findings = JsonSerializer.SerializeToDocument(Findings(v), Contract.Json),
                PreviewNotice = v.Opaque ? "這個檔案在舊平台經人工查核後開放，不提供線上預覽。" : null,
            });
        }
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var space = await db.Spaces.Where(s => s.OwnerId == owner).Select(s => s.Id).SingleAsync(stop);
        var folder = await Folder(package, space, old.Folder, stop);
        var now = calendar.Now;
        db.Documents.Add(new()
        {
            Id = id, SpaceId = space, FolderId = folder, Name = old.Trashed ? Name(old) : await Free(space, folder, Name(old), stop), ResponsibleId = owner,
            Level = versions.Single(v => v.Number == old.Version).Level!.Value, CurrentVersion = old.Version, CreatedAt = versions[0].CreatedAt, UpdatedAt = versions[^1].CreatedAt,
            DeletedAt = old.Trashed ? now : null, ArchivedAt = old.Locked ? now : null,
        });
        db.Versions.AddRange(versions);
        foreach (var v in versions.Where(v => v.PreviewNotice is null)) jobs.Add(JobKind.Preview, v.Id, bulk: true);
        audit.Append(new(actor, "import.document", "ok", space, id, Detail: new { package = package.Digest, old = old.Id, versions = versions.Count }));
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
        db.ChangeTracker.Clear();
    }

    /// <summary>What the old platform found, in the words of this one.</summary>
    static InspectResult Findings(OldVersion v)
    {
        var found = v.Findings;
        string? Text(string name) => found.ValueKind == JsonValueKind.Object && found.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        Dictionary<string, int> fields = [];
        if (found.ValueKind == JsonValueKind.Object && found.TryGetProperty("fields", out var listed) && listed.ValueKind == JsonValueKind.Object)
            foreach (var field in listed.EnumerateObject()) if (field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out var count)) fields[field.Name] = count;
        return new(v.Opaque ? "opaque" : "ok", v.Level, fields, Text("method") ?? "imported", Text("antivirus") == "clean" ? "clean" : "off", false, null, null);
    }

    /// <summary>The old platform allowed some names that this one refuses. The document counts more than its name.</summary>
    static string Name(OldDocument old)
    {
        try { return FileNames.Clean(old.Name); }
        catch (Fault) { return $"匯入文件 {old.Id}{(Path.GetExtension(old.Name) is { Length: > 1 and < 10 } type && type[1..].All(char.IsAsciiLetterOrDigit) ? type : "")}"; }
    }

    async Task<string> Free(Guid space, Guid? folder, string name, CancellationToken stop)
    {
        var (stem, type) = (Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
        for (var (n, next) = (1, name); ; next = $"{(stem.Length > 160 ? stem[..160] : stem)} ({++n}){type}")
            if (!await db.Documents.AnyAsync(d => d.SpaceId == space && d.FolderId == folder && d.DeletedAt == null && d.Name.ToLower() == next.ToLower(), stop)) return next;
    }

    /// <summary>Folders of the old platform were only a path. Each step becomes a folder that is known by its path.</summary>
    async Task<Guid?> Folder(Package package, Guid space, string path, CancellationToken stop)
    {
        Guid? parent = null;
        var walked = "";
        foreach (var step in path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            walked += "/" + step;
            var id = package.IdOf("folder", $"{space}{walked}");
            if (!await db.Folders.AnyAsync(f => f.Id == id, stop))
            {
                var name = Organization.Text(step, "資料夾名稱");
                // One that a colleague made since is left alone, and this one gets a number.
                for (var n = 2; await db.Folders.AnyAsync(f => f.SpaceId == space && f.ParentId == parent && f.Name.ToLower() == name.ToLower(), stop); n++) name = $"{step} ({n})";
                db.Folders.Add(new() { Id = id, SpaceId = space, ParentId = parent, Name = name });
                await db.SaveChangesAsync(stop);
            }
            parent = id;
        }
        return parent;
    }

    /// <summary>An earlier run may have ended before this step. What a manager has finished since is not opened again.</summary>
    async Task HandOver(Package package, List<OldDocument> brought, Dictionary<string, Account> matches, CancellationToken stop)
    {
        Guid[] Owners(IEnumerable<OldDocument> documents) => [.. documents.Select(d => matches[SignIn.Normalize(d.Owner)].Id).Distinct()];
        var (all, fresh) = (Owners(package.Documents), Owners(brought));
        foreach (var person in await db.People.Where(p => all.Contains(p.Id) && !p.Active && (fresh.Contains(p.Id) || !db.Handovers.Any(h => h.PersonId == p.Id))).Select(p => new { p.Id, Department = p.Positions.Select(x => (Guid?)x.DepartmentId).FirstOrDefault() }).ToListAsync(stop))
        {
            await using var tx = await db.Database.BeginTransactionAsync(stop);
            await handovers.Open(person.Id, HandoverKind.Left, person.Department);
            await tx.CommitAsync(stop);
        }
    }

    /// <summary>
    /// Written as events of today that carry the old one whole. The chain accepts nothing older than its end, and
    /// this platform can only vouch for the moment when it received them.
    /// </summary>
    async Task<long> History(Package package, Dictionary<string, Account> matches, Action<string>? say, CancellationToken stop)
    {
        var last = await db.Database.SqlQuery<Highest>($"""
            select detail->>'log' as log, max((detail->>'id')::bigint) as id from audit_events
            where action = 'import.event' and detail->>'source' = {package.Source} group by 1
            """).ToDictionaryAsync(x => x.Log, x => x.Id, stop);
        var documents = (await db.Documents.Select(d => d.Id).ToListAsync(stop)).ToHashSet();
        var versions = (await db.Versions.Select(v => v.Id).ToListAsync(stop)).ToHashSet();
        long added = 0;
        foreach (var rows in package.Events().Where(e => e.RootElement.GetProperty("id").GetInt64() > last.GetValueOrDefault(e.RootElement.GetProperty("log").GetString()!)).Chunk(EventBatch))
        {
            foreach (var row in rows)
            {
                var old = row.RootElement;
                long? Number(string name) => old.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
                var (document, version) = (Number("doc"), Number("version"));
                Guid? documentId = document is { } d && package.IdOf("document", d) is var at && documents.Contains(at) ? at : null;
                Guid? versionId = documentId is not null && version is { } v && package.IdOf("version", $"{document}/{v}") is var one && versions.Contains(one) ? one : null;
                var login = old.TryGetProperty("actor", out var name) && name.ValueKind == JsonValueKind.String ? SignIn.Normalize(name.GetString()!) : "";
                db.AuditEvents.Add(new()
                {
                    At = calendar.Now, RequestId = request.Id, PolicyRevision = policy.Revision, Action = "import.event", Result = "ok", ActorId = matches.TryGetValue(login, out var actor) ? actor.Id : null,
                    DocumentId = documentId, VersionId = versionId,
                    Detail = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>(old.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, (object?)p.Value))) { ["source"] = package.Source }, JsonSerializerOptions.Web),
                });
                row.Dispose();
            }
            await db.SaveChangesAsync(stop);
            db.ChangeTracker.Clear();
            await chain.Extend(stop);
            added += rows.Length;
            say?.Invoke($"已匯入 {added} 筆舊紀錄");
        }
        return added;
    }

    sealed record Highest(string Log, long Id);
}
