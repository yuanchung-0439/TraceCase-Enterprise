using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;

namespace TraceCase.Core.Search;

/// <summary>Model: chosen by the model. Extract: the closest sentences, because there is no model or it did not help. Insufficient: nothing fits.</summary>
public enum AnswerMode { Model, Extract, Insufficient }
public sealed record Citation(Guid DocumentId, string Name, int Version, int Page, string Quote);
public sealed record Answer(AnswerMode Mode, IReadOnlyList<Citation> Citations);

/// <summary>Answers a question with sentences copied from documents, never with text of its own.</summary>
public sealed partial class AnswerService(TraceDb db, AccessPolicy access, ModelClient model, AuditLog audit)
{
    const int LongestQuestion = 200, Passages = 12, Offered = 24;

    sealed record Sentence(Guid VersionId, int Page, string Text, int Own, int Score);
    sealed record Source(Guid VersionId, int Page, string Text, Guid DocumentId, string Name, int Number);

    public async Task<Answer> Ask(Guid me, string? question, Guid? documentId, CancellationToken stop = default)
    {
        if (string.IsNullOrWhiteSpace(question) || question.Length > LongestQuestion) throw new Fault("bad_question", $"請輸入問題，最多 {LongestQuestion} 個字。", 422);
        if (documentId is { } only) await access.Demand(me, only, DocAction.Read);

        var terms = Terms.Of(Filler().Replace(question, " "));
        // People rarely know the wording of a policy, so the model may add some. Only the model then judges what those bring in.
        var more = terms.Length == 0 ? null : await model.Words(question.Trim(), stop);
        var sentences = terms.Length == 0 ? [] : await Closest(me, terms, Terms.Of(string.Join(' ', more ?? [])), documentId, stop);
        var picked = sentences.Count == 0 ? null : await model.Pick(question.Trim(), [.. sentences.Select(s => s.Text)], stop);
        var chosen = picked is null ? sentences.Where(s => s.Own >= Enough(terms)).OrderByDescending(s => s.Own).Take(3).ToList() : [.. picked.Select(n => sentences[n])];

        // The model may have taken a while. Only what this person can still open is quoted.
        var pages = await Open(me, chosen.Select(c => c.VersionId).Distinct().ToArray(), stop);
        List<Citation> citations = [];
        foreach (var c in chosen)
            if (pages.FirstOrDefault(p => p.VersionId == c.VersionId && p.Page == c.Page) is { } page && page.Text.Contains(c.Text, StringComparison.Ordinal))
                citations.Add(new(page.DocumentId, page.Name, page.Number, c.Page, c.Text));
        var mode = citations.Count == 0 ? AnswerMode.Insufficient : picked is null ? AnswerMode.Extract : AnswerMode.Model;
        var detail = new { mode = mode.ToString(), quotes = citations.Count };
        if (citations.Count == 0) audit.Append(new(me, "search.ask", "ok", DocumentId: documentId, Detail: detail));
        foreach (var document in citations.Select(c => c.DocumentId).Distinct()) audit.Append(new(me, "search.ask", "ok", DocumentId: document, Detail: detail));
        await db.SaveChangesAsync(stop);
        return new(mode, citations);
    }

    static int Enough(string[] terms) => Math.Min(2, terms.Length);

    async Task<List<Sentence>> Closest(Guid me, string[] own, string[] more, Guid? documentId, CancellationToken stop)
    {
        var terms = own.Union(more).ToArray();
        var enough = more.Length > 0 ? 1 : Enough(own);
        var open = await (await access.Shown(me)).Where(s => documentId == null || s.DocumentId == documentId).Select(s => s.VersionId).ToArrayAsync(stop);
        var pages = await SearchService.Readable(db, open)
            .Where(p => p.Terms.Any(t => terms.Contains(t)))
            .Select(p => new { p.VersionId, p.Page, p.Text, Score = p.Terms.Count(t => terms.Contains(t)) })
            .Where(p => p.Score >= enough).OrderByDescending(p => p.Score).ThenBy(p => p.VersionId).ThenBy(p => p.Page).Take(Passages).ToListAsync(stop);
        return [.. pages.SelectMany(p => Sentences().Matches(p.Text).Select(m => m.Value.Trim()).Where(s => s.Length > 1)
                .Select(s => new Sentence(p.VersionId, p.Page, s, Terms.Of(s).Intersect(own).Count(), Terms.Of(s).Intersect(terms).Count())))
            .Where(s => s.Score >= enough).DistinctBy(s => s.Text).OrderByDescending(s => s.Score).Take(Offered)];
    }

    async Task<List<Source>> Open(Guid me, Guid[] versions, CancellationToken stop)
    {
        if (versions.Length == 0) return [];
        var open = await (await access.Shown(me)).Where(s => versions.Contains(s.VersionId)).Select(s => s.VersionId).ToArrayAsync(stop);
        return await SearchService.Readable(db, open)
            .Join(db.Versions, p => p.VersionId, v => v.Id, (p, v) => new Source(p.VersionId, p.Page, p.Text, v.DocumentId, v.Document.Name, v.Number)).ToListAsync(stop);
    }

    /// <summary>Words that only make it a question. They appear everywhere and point nowhere.</summary>
    [GeneratedRegex("請問|請教|為什麼|為何|什麼|甚麼|多少|多久|如何|怎麼|怎樣|是否|可不可以|可以|能不能|需不需要|需要|應該|哪些|哪裡|哪個|哪一|何時|時候|有沒有|有?幾[天日次個人年月份]|嗎|呢|的|是")]
    private static partial Regex Filler();

    [GeneratedRegex(@"[^。！？!?\r\n]{1,200}[。！？!?]?")]
    private static partial Regex Sentences();
}
