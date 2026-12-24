using System.Text.Json;
using System.Text.Json.Serialization;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Jobs;

/// <summary>What the Python engine receives and reports. Described for both sides in contracts/job.schema.json.</summary>
public sealed record JobTicket(Guid Id, string Kind, int Schema, Guid Lease, JobInput Input, EnginePolicy Policy, InspectResult? Scan,
    JobInput? Previous, Stamp? Stamp, string[]? Roots, string[]? Crls);
public sealed record JobInput(string Url, string Sha256, long Size, string Name);
public sealed record EnginePolicy(int Revision, string[] Terms, double Threshold, Level Hold, string PublicPrefix);

/// <summary>Verdict is ok, opaque (nobody could read it) or blocked.</summary>
public sealed record InspectResult(string Verdict, Level Level, Dictionary<string, int> Fields, string Method, string Antivirus, bool DisplayOnly, string? DisplayDigest, string? Reason);
public sealed record PreviewResult(int Pages, string? Notice);

/// <summary>What the approval page shows. Row times are already in the organization's time zone.</summary>
public sealed record Stamp(string Title, string Number, int Version, string SourceSha256, string Signer, StampRow[] Rows, string? Notice);
public sealed record StampRow(string Step, string Person, string At);

/// <summary>Notice says why there is no final PDF. Changes is null when no earlier version is in force.</summary>
public sealed record RenderResult(int Pages, int Signatures, int? Changes, string? Notice);
/// <summary>The reserved space runs from Before up to After, including its angle brackets.</summary>
public sealed record SealResult(int Before, int After, int Length);
public sealed record VerifyResult(bool Valid, bool Trusted, bool WholeFile, DateTimeOffset? Timestamp, string? Signer, bool EarlierSignaturesValid);
/// <summary>The same facts about a file that a person signed elsewhere. Unchanged and Added compare it with the one they were given.</summary>
public sealed record PersonalResult(bool Valid, bool Trusted, bool WholeFile, DateTimeOffset? Timestamp, string? Signer, bool EarlierSignaturesValid,
    bool Unchanged, int Added, string? Certificate, bool Locked, bool Revoked);
public sealed record DoneReport<T>(T Result);
public sealed record FailReport(string Code, bool Retry);
public sealed record ClaimRequest(string[] Kinds, int Wait);

public static class Contract
{
    public const int Schema = 3;

    /// <summary>Unknown or missing fields are errors, so the two sides cannot drift apart quietly.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };
}

/// <summary>Read from the Policy section. Raise Revision with every change so older results are checked again.</summary>
public sealed class Policy
{
    public int Revision { get; init; }
    public string[] Terms { get; init; } = [];
    public double Threshold { get; init; } = 0.90;
    /// <summary>Files at this level or above wait for a person even when inspection succeeds.</summary>
    public Level Hold { get; init; } = Level.L5;
    public string PublicPrefix { get; init; } = "";
    public bool RequireAntivirus { get; init; }

    public EnginePolicy ForEngine() => new(Revision, Terms, Threshold, Hold, PublicPrefix);
}
