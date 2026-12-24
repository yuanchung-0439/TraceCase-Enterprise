namespace TraceCase.Core.Documents;

public static class LevelRules
{
    /// <summary>A new version can raise the level but never lower it. Lowering needs an approval.</summary>
    public static Level Final(Level? chosen, Level detected, Level? previous) =>
        new[] { chosen ?? Level.L1, detected, previous ?? Level.L1 }.Max();
}
