namespace TraceCase.Core.Documents;

/// <summary>A file on its way in. Kept in the database so any API node can take the next chunk.</summary>
public sealed class Upload
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid OwnerId { get; init; }
    public required Guid SpaceId { get; init; }
    public Guid? FolderId { get; init; }
    public Guid? DocumentId { get; init; }
    public int? BaseVersion { get; init; }
    public required string Name { get; init; }
    public required long Size { get; init; }
    public Level? Chosen { get; init; }
    public required string StorageId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>Set once, when the upload became a version.</summary>
    public Guid? VersionId { get; set; }
    public string Key => $"uploads/{Id:n}";
    public List<UploadPart> Parts { get; init; } = [];
}

public sealed class UploadPart
{
    public Guid UploadId { get; init; }
    public int Number { get; init; }
    public required string ETag { get; init; }
}
