namespace TraceCase.Core.Documents;

/// <summary>What a person must do before downloading.</summary>
public enum DownloadRule { Direct, Purpose, Approval }

public static class LevelRules
{
    /// <summary>An older version follows the document's level today, not the level it once had.</summary>
    public static Level Of(Version version) => Highest(version.Document.Level, version.Level);

    public static Level Highest(Level one, Level? other) => other > one ? other.Value : one;

    public static DownloadRule Download(Level level) => level switch
    {
        Level.L1 or Level.L2 => DownloadRule.Direct,
        Level.L3 => DownloadRule.Purpose,
        _ => DownloadRule.Approval,
    };

    /// <summary>A new version can raise the level but never lower it. Lowering needs an approval.</summary>
    public static Level Final(Level? chosen, Level detected, Level? previous) =>
        new[] { chosen ?? Level.L1, detected, previous ?? Level.L1 }.Max();
}
