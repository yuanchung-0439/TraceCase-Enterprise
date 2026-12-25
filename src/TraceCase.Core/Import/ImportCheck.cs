using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Import;

/// <summary>One person and one document, with the number that the document had on the old platform.</summary>
public sealed record Reader(string Login, string Document, long Old);
/// <summary>Wider: can read it now and could not before. Lost: the other way round, so the owner has to share it again.</summary>
public sealed record CheckResult(bool Ok, int Documents, int Versions, IReadOnlyList<string> Problems, IReadOnlyList<Reader> Wider, IReadOnlyList<Reader> Lost);

/// <summary>
/// Compares what is stored now with the package. Shares no code with the import except for the numbers: every file is
/// read back, and access is asked from the same policy that answers the pages.
/// </summary>
public sealed class ImportCheck(TraceDb db, ObjectStore objects, AccessPolicy access)
{
    public async Task<CheckResult> Run(string folder, string digest, Action<string>? say = null, CancellationToken stop = default)
    {
        var package = new Package(folder, digest);
        List<string> problems = [];
        var (documents, versions) = (0, 0);
        foreach (var old in package.Documents)
        {
            var id = package.IdOf("document", old.Id);
            var name = $"「{old.Name}」（舊編號 {old.Id}）";
            if (!await db.Documents.AnyAsync(d => d.Id == id, stop))
            {
                problems.Add($"{name}沒有匯入。");
                continue;
            }
            documents++;
            var here = await db.Versions.AsNoTracking().Where(v => v.DocumentId == id).ToDictionaryAsync(v => v.Number, stop);
            foreach (var v in old.Versions)
            {
                if (!here.TryGetValue(v.Number, out var version) || version.Id != package.IdOf("version", $"{old.Id}/{v.Number}"))
                {
                    problems.Add($"{name}缺少第 {v.Number} 版。");
                    continue;
                }
                versions++;
                if (version.Level != v.Level) problems.Add($"{name}第 {v.Number} 版的分級不同：原本是 {v.Level}，現在是 {version.Level}。");
                if (version.Sha256 != v.Sha256 || version.Size != v.Size || await Stored(version, stop) != v.Sha256) problems.Add($"{name}第 {v.Number} 版的內容和原本不同，或檔案不見了。");
            }
            if (documents % 100 == 0) say?.Invoke($"已核對 {documents}/{package.Documents.Count} 份文件");
        }

        var olds = package.Documents.ToDictionary(d => package.IdOf("document", d.Id));
        var ids = olds.Keys.ToArray();
        // Under what name each old account is known here.
        var people = await db.People.AsNoTracking().Select(p => new { p.Id, p.Login, p.Issuer, p.Subject, p.Active }).ToListAsync(stop);
        var known = package.People.ToDictionary(p => p.Login, p => people.FirstOrDefault(x => p.Subject is { } s && x.Issuer == s.Issuer && x.Subject == s.Sub)?.Id
            ?? people.FirstOrDefault(x => x.Login == SignIn.Normalize(p.Login))?.Id);
        var before = olds.ToDictionary(d => d.Key, d => d.Value.Readers.Select(r => known.GetValueOrDefault(r)).OfType<Guid>().ToHashSet());
        List<Reader> wider = [], lost = [];
        foreach (var person in people.Where(p => p.Active))
        {
            // Deleted documents count too: whoever could put one back could read it then.
            var now = (await (await access.Visible(person.Id)).Where(d => ids.Contains(d.Id)).Select(d => d.Id).ToListAsync(stop)).ToHashSet();
            wider.AddRange(now.Where(d => !before[d].Contains(person.Id)).Select(d => new Reader(person.Login, olds[d].Name, olds[d].Id)));
            wider.AddRange((await (await access.Restorable(person.Id)).Where(d => ids.Contains(d.Id)).Select(d => d.Id).ToListAsync(stop)).Where(d => !before[d].Contains(person.Id))
                .Select(d => new Reader(person.Login, olds[d].Name, olds[d].Id)));
            lost.AddRange(before.Where(d => !olds[d.Key].Trashed && d.Value.Contains(person.Id) && !now.Contains(d.Key)).Select(d => new Reader(person.Login, olds[d.Key].Name, olds[d.Key].Id)));
        }
        return new(problems.Count == 0 && wider.Count == 0, documents, versions, problems, wider, lost);
    }

    async Task<string?> Stored(Documents.Version version, CancellationToken stop)
    {
        if (version.ObjectKey is null) return null;
        try
        {
            await using var content = await objects.Open(version.Zone, version.ObjectKey, stop);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, stop));
        }
        catch (ObjectMissing) { return null; }
    }
}
