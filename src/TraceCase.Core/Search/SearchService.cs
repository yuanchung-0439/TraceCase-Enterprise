using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;

namespace TraceCase.Core.Search;

public sealed record SearchInput(string Q, Guid? SpaceId = null, Guid? TypeId = null, string? Extension = null, Guid? ResponsibleId = null, DateOnly? From = null, DateOnly? To = null, bool Shared = false, string? Cursor = null);
/// <summary>Plain text. The page decides how a match looks, so nothing from a file is ever treated as markup.</summary>
public sealed record Piece(string Text, bool Match);
/// <summary>Page is null when only the name matched.</summary>
public sealed record Hit(Guid DocumentId, string Name, Guid SpaceId, string SpaceName, Level Level, int Version, DateTimeOffset UpdatedAt, int? Page, IReadOnlyList<Piece> Snippet);
/// <summary>NamesOnly: the words were too short to look for inside files. Skipped: words left out for that reason.</summary>
public sealed record SearchResult(IReadOnlyList<Hit> Items, string? Next, bool NamesOnly, IReadOnlyList<string> Skipped);

public sealed class SearchService(TraceDb db, AccessPolicy access, OrganizationCalendar calendar, JobQueue jobs, AuditLog audit)
{
    const int PageSize = 20, LongestQuery = 200, MostWords = 10;

    public async Task<SearchResult> Find(Guid me, SearchInput input, CancellationToken stop = default)
    {
        var all = Words(input.Q);
        var words = all.Where(w => w.Length > 1 && Terms.Of(w).Length > 0).ToArray();
        var namesOnly = words.Length == 0;
        var skipped = namesOnly ? [] : all.Except(words).ToArray();
        if (namesOnly) words = all;

        // First what this person may open, then the words, only inside that. In one query the database guesses the order wrong and takes seconds.
        // shortcut: reads the whole list each time, about 100 ms for every 10,000 documents one person may open. Keep it in a table when that passes 40,000.
        var open = await (
            from s in access.Shown(me)
            join d in Filter(me, input) on s.DocumentId equals d.Id
            join v in db.Versions on s.VersionId equals v.Id
            select new Candidate(d.Id, v.Id, d.Name, d.SpaceId, d.Level, v.Level, v.Number, d.UpdatedAt)).ToListAsync(stop);
        var rows = open.Select(c => (Hit: c, ByName: words.All(c.Named)));
        if (namesOnly) rows = rows.Where(r => r.ByName);
        if (!string.IsNullOrEmpty(input.Cursor))
        {
            if (input.Cursor.Split('_') is not [var first, var ticks, var last] || first is not ("0" or "1")
                || !long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) || at > DateTimeOffset.MaxValue.Ticks || !Guid.TryParse(last, out var id))
                throw new Fault("bad_cursor", "清單位置已失效，請重新整理頁面。", 422);
            var after = (first == "1", at, id);
            rows = rows.Where(r => (r.ByName, r.Hit.UpdatedAt.UtcTicks, r.Hit.Id).CompareTo(after) < 0);
        }
        var order = rows.OrderByDescending(r => (r.ByName, r.Hit.UpdatedAt.UtcTicks, r.Hit.Id)).ToList();
        // Best first and in growing steps: a common word fills the page from the first few, and a rare one is quick to look up anywhere.
        List<(Candidate Hit, bool ByName)> found = [];
        for (int at = 0, step = 500; at < order.Count && found.Count <= PageSize; at += step, step *= 10)
        {
            var batch = order.GetRange(at, Math.Min(step, order.Count - at));
            foreach (var word in words)
            {
                var rest = batch.Where(r => !r.Hit.Named(word)).Select(r => r.Hit.VersionId).ToArray();
                var inside = rest.Length == 0 ? [] : await Containing(rest, word).ToHashSetAsync(stop);
                batch.RemoveAll(r => !r.Hit.Named(word) && !inside.Contains(r.Hit.VersionId));
            }
            found.AddRange(batch);
        }
        var more = found.Count > PageSize;
        if (more) found.RemoveRange(PageSize, found.Count - PageSize);

        var pages = namesOnly ? [] : await Best([.. found.Select(f => f.Hit.VersionId)], words, stop);
        var spaces = found.Select(f => f.Hit.SpaceId).Distinct().ToArray();
        var names = await db.Spaces.Where(s => spaces.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, stop);
        audit.Append(new(me, "search.run", "ok", input.SpaceId, Detail: new { words = all.Length, found = found.Count }));
        await db.SaveChangesAsync(stop);
        return new([.. found.Select(f =>
        {
            var (hit, page) = (f.Hit, pages.GetValueOrDefault(f.Hit.VersionId));
            return new Hit(hit.Id, hit.Name, hit.SpaceId, names[hit.SpaceId], LevelRules.Highest(hit.Level, hit.VersionLevel), hit.Number, hit.UpdatedAt, page?.Page, page is null ? [] : Snippet(page.Text, words));
        })], more ? string.Create(CultureInfo.InvariantCulture, $"{(found[^1].ByName ? 1 : 0)}_{found[^1].Hit.UpdatedAt.UtcTicks}_{found[^1].Hit.Id:n}") : null, namesOnly, skipped);
    }

    sealed record Candidate(Guid Id, Guid VersionId, string Name, Guid SpaceId, Level Level, Level? VersionLevel, int Number, DateTimeOffset UpdatedAt)
    {
        readonly string clean = Terms.Clean(Name);
        public bool Named(string word) => clean.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A page is sent again when the job was interrupted or the level changed, so this replaces what was there.</summary>
    public async Task Index(Guid versionId, int page, string text)
    {
        var passage = Passage.Of(versionId, page, text);
        await db.Database.ExecuteSqlAsync($"""
            insert into passages (version_id, page, text, terms) values ({versionId}, {page}, {passage.Text}, {passage.Terms})
            on conflict (version_id, page) do update set text = excluded.text, terms = excluded.terms
            """);
    }

    /// <summary>Draws the preview again for files released before searching existed. Returns how many.</summary>
    public async Task<int> Reindex()
    {
        var missing = await db.Versions.Where(v => v.Safety == Safety.Available && v.PreviewPages > 0 && v.Document.DeletedAt == null
                && !db.Passages.Any(p => p.VersionId == v.Id)
                && !db.Jobs.Any(j => j.VersionId == v.Id && j.Kind == JobKind.Preview && (j.State == JobState.Waiting || j.State == JobState.Running)))
            .Select(v => v.Id).ToListAsync();
        foreach (var id in missing) jobs.Add(JobKind.Preview, id, bulk: true);
        await db.SaveChangesAsync();
        return missing.Count;
    }

    static string[] Words(string? q)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length > LongestQuery) throw Bad($"請輸入要找的字詞，最多 {LongestQuery} 個字。");
        // Split first: a space the person typed separates two words, one that recognition left does not.
        var words = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Terms.Clean).SelectMany(w => w.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return words.Length is 0 or > MostWords ? throw Bad($"請輸入 1 到 {MostWords} 個字詞，以空白分開。") : words;
    }

    static Fault Bad(string message) => new("bad_search", message, 422);

    IQueryable<Document> Filter(Guid me, SearchInput input)
    {
        var documents = db.Documents.AsNoTracking();
        if (input.SpaceId is { } space) documents = documents.Where(d => d.SpaceId == space);
        if (input.Shared)
        {
            var held = access.Held(me);
            documents = documents.Where(d => held.Any(g => g.DocumentId == d.Id));
        }
        if (input.TypeId is { } type) documents = documents.Where(d => d.TypeId == type);
        if (input.ResponsibleId is { } person) documents = documents.Where(d => d.ResponsibleId == person);
        if (!string.IsNullOrWhiteSpace(input.Extension))
        {
            var like = Like.Contains("." + input.Extension.Trim().TrimStart('.'))[..^1];
            documents = documents.Where(d => EF.Functions.ILike(d.Name, like, "\\"));
        }
        if (input.From is { Year: < 2000 or > 9000 } || input.To is { Year: < 2000 or > 9000 }) throw Bad("日期不正確。");
        if (input.From is { } from)
        {
            var start = calendar.EndOf(from.AddDays(-1));
            documents = documents.Where(d => d.UpdatedAt >= start);
        }
        if (input.To is { } to)
        {
            var end = calendar.EndOf(to);
            documents = documents.Where(d => d.UpdatedAt < end);
        }
        return documents;
    }

    /// <summary>Which of these versions show the word on a page that the preview would open.</summary>
    IQueryable<Guid> Containing(Guid[] versions, string word)
    {
        var (terms, like) = (Terms.Of(word), Like.Contains(word));
        return Readable(db, versions).Where(p => terms.All(t => p.Terms.Contains(t)) && EF.Functions.ILike(p.Text, like, "\\")).Select(p => p.VersionId).Distinct();
    }

    /// <summary>The pages of these versions that the preview would open. The caller has checked who may read the versions.</summary>
    internal static IQueryable<Passage> Readable(TraceDb db, Guid[] versions) =>
        from p in db.Passages.AsNoTracking()
        join v in db.Versions.Where(AccessPolicy.PreviewAllowed) on p.VersionId equals v.Id
        where versions.Contains(p.VersionId) && p.Page <= v.PreviewPages
        select p;

    /// <summary>For each version the page with most of the words, then the earliest.</summary>
    async Task<Dictionary<Guid, Passage>> Best(Guid[] versions, string[] words, CancellationToken stop)
    {
        var likes = words.Select(Like.Contains).ToArray();
        return await db.Passages.FromSql($"""
            select distinct on (p.version_id) p.* from passages p join versions v on v.id = p.version_id
            where p.version_id = any({versions}) and p.page <= v.preview_pages and p.text ilike any({likes})
            order by p.version_id, (select count(*) from unnest({likes}) word where p.text ilike word) desc, p.page
            """).Where(p => db.Versions.Where(AccessPolicy.PreviewAllowed).Any(v => v.Id == p.VersionId)).AsNoTracking().ToDictionaryAsync(p => p.VersionId, stop);
    }

    static List<Piece> Snippet(string text, string[] words)
    {
        const int before = 40, after = 110;
        var middle = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var (from, to) = (Math.Max(0, middle - before), Math.Min(text.Length, middle + after));
        if (from > 0 && char.IsLowSurrogate(text[from])) from++;
        if (to < text.Length && char.IsLowSurrogate(text[to])) to--;
        List<Piece> pieces = [];
        for (var at = from; at < to;)
        {
            var (start, length) = words.Select(w => (Start: text.IndexOf(w, at, to - at, StringComparison.OrdinalIgnoreCase), w.Length))
                .Where(m => m.Start >= 0).OrderBy(m => m.Start).ThenByDescending(m => m.Length).FirstOrDefault((to, 0));
            if (start > at) pieces.Add(new(text[at..start], false));
            if (length > 0) pieces.Add(new(text.Substring(start, length), true));
            at = start + length;
        }
        return pieces;
    }
}
