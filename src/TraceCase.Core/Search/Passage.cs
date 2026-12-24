namespace TraceCase.Core.Search;

/// <summary>What one page of the preview shows, for finding the document. Empty when the page is hidden.</summary>
public sealed class Passage
{
    /// <summary>More than the engine reads from a whole document.</summary>
    public const int Limit = 60_000;

    public Guid VersionId { get; init; }
    public int Page { get; init; }
    public required string Text { get; init; }
    public required string[] Terms { get; init; }

    public static Passage Of(Guid versionId, int page, string text) =>
        new() { VersionId = versionId, Page = page, Text = Search.Terms.Clean(text), Terms = Search.Terms.Of(text) };
}
