using TraceCase.Core.Governance;
using System.Text.Json;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Documents;

public enum Level { L1 = 1, L2, L3, L4, L5 }

public enum Safety { Checking, Available, NeedsReview, Blocked }

/// <summary>Belongs to a space. The responsible person answers for it but does not own it.</summary>
public sealed class Document
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SpaceId { get; set; }
    public Guid? FolderId { get; set; }
    public required string Name { get; set; }
    public required Guid ResponsibleId { get; set; }
    /// <summary>Set for controlled documents, which go through approval.</summary>
    public Guid? TypeId { get; set; }
    public Level Level { get; set; } = Level.L1;
    /// <summary>The newest version others may read. Null until the first one passes inspection.</summary>
    public int? CurrentVersion { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>Out of daily use. It can still be read, but not changed.</summary>
    public DateTimeOffset? ArchivedAt { get; set; }
    /// <summary>Its files are gone. The row stays, so its history still has something to point at.</summary>
    public DateTimeOffset? DestroyedAt { get; set; }
    public DateOnly? NextReviewOn { get; set; }
    public DateOnly? ReviewedOn { get; set; }
    public ReviewTold ReviewTold { get; set; }
    public uint Revision { get; private set; }
}

/// <summary>Everyone who was there while a version was edited online.</summary>
public sealed class VersionEditor
{
    public required Guid VersionId { get; init; }
    public required Guid PersonId { get; init; }
}

/// <summary>The bytes never change after upload. Only the inspection outcome is filled in.</summary>
public sealed class Version
{
    public const int MaxPages = 100;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid DocumentId { get; init; }
    public Document Document { get; init; } = null!;
    public required int Number { get; init; }
    public string? Sha256 { get; set; }
    public required long Size { get; init; }
    public Level? Chosen { get; init; }
    public Level? Level { get; set; }
    public Safety Safety { get; set; }
    public Stage Stage { get; set; }
    /// <summary>Chosen by the requester. The day counts where the organization is.</summary>
    public DateOnly? EffectiveOn { get; set; }
    public DateOnly? RetiredOn { get; set; }
    public string? Reason { get; set; }
    public JsonDocument? Findings { get; set; }
    public string? ObjectKey { get; set; }
    public int PreviewPages { get; set; }
    /// <summary>Why there is no preview, or why it is incomplete.</summary>
    public string? PreviewNotice { get; set; }
    /// <summary>The person who released a file the engine could not judge.</summary>
    public Guid? ClearedById { get; set; }
    /// <summary>What the reviewer wrote, shown to the uploader.</summary>
    public string? ReviewNote { get; set; }
    /// <summary>Until then a blocked file stays in quarantine and its uploader may ask for a review.</summary>
    public DateTimeOffset? AppealUntil { get; set; }
    /// <summary>Why the uploader thinks that the file was blocked by mistake.</summary>
    public string? Appeal { get; set; }
    public required Guid UploadedById { get; init; }
    public Zone Zone => ZoneOf(Safety, Level);
    public static Zone ZoneOf(Safety safety, Level? level) => safety == Safety.Available ? ObjectStore.ZoneOf(level!.Value) : Zone.Q;
    public string PageKey(int number) => $"previews/{Id:n}/{number}.json";
    public DateTimeOffset CreatedAt { get; init; }
}
