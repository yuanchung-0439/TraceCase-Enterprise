using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace TraceCase.Core.Documents;

/// <summary>Where a version stands in publishing. Safety is separate: only an available version can be submitted.</summary>
public enum Stage { Draft, InReview, Approved, Effective, Retired }

/// <summary>The only place that changes a version's stage.</summary>
public static class Lifecycle
{
    public static void Move(Version version, Stage to)
    {
        if ((version.Stage, to) is not ((Stage.Draft, Stage.InReview) or (Stage.InReview, Stage.Draft) or (Stage.InReview, Stage.Approved)
            or (Stage.Approved, Stage.Effective) or (Stage.Approved, Stage.Retired) or (Stage.Effective, Stage.Retired)))
            throw new Fault("bad_stage", "這個版本目前的狀態不能執行這個動作，請重新整理頁面。");
        version.Stage = to;
    }

    /// <summary>
    /// Approved with a date that has come. The date decides, so readers are right even before the timer has
    /// marked the version. When several qualify, the highest number counts.
    /// </summary>
    public static Expression<Func<Version, bool>> InForce(DateOnly today) =>
        v => (v.Stage == Stage.Approved || v.Stage == Stage.Effective) && v.EffectiveOn <= today;

    /// <summary>
    /// Whether readers of a controlled document go by another version than this one. The document keeps the level of
    /// that version, so a draft nobody approved cannot take it away from them.
    /// </summary>
    public static async Task<bool> Waits(TraceDb db, Version version) => version.Document.TypeId is not null
        && await db.Versions.AnyAsync(v => v.DocumentId == version.DocumentId && v.Id != version.Id && (v.Stage == Stage.Approved || v.Stage == Stage.Effective));

    /// <summary>Signers decide about what they see, so nothing may change underneath them.</summary>
    public static async Task DemandNotInReview(TraceDb db, Guid documentId)
    {
        if (await db.Versions.AnyAsync(v => v.DocumentId == documentId && v.Stage == Stage.InReview))
            throw new Fault("in_review", "這份文件正在審核，不能修改。請先撤回送審，或等審核完成。");
    }

    public static readonly Expression<Func<Version, bool>> Uninspected = v => v.Safety == Safety.Checking || v.Safety == Safety.NeedsReview;

    /// <summary>Whoever starts from the version before it would later replace that work without knowing.</summary>
    public static async Task DemandInspected(TraceDb db, Guid documentId, string next)
    {
        if (await db.Versions.Where(v => v.DocumentId == documentId).AnyAsync(Uninspected))
            throw new Fault("version_pending", $"上一版還在檢測或等待查核，完成後才能{next}。");
    }
}
