using System.Text.Json;
using System.Text.Json.Serialization;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Jobs;

/// <summary>What the Python engine receives and reports. Described for both sides in contracts/job.schema.json.</summary>
public sealed record JobTicket(Guid Id, string Kind, int Schema, Guid Lease, JobInput Input, EnginePolicy Policy, InspectResult? Scan);
public sealed record JobInput(string Url, string Sha256, long Size, string Name);
public sealed record EnginePolicy(int Revision, string[] Terms, double Threshold, Level Hold, string PublicPrefix);

/// <summary>Verdict is ok, opaque (nobody could read it) or blocked.</summary>
public sealed record InspectResult(string Verdict, Level Level, Dictionary<string, int> Fields, string Method, string Antivirus, bool DisplayOnly, string? DisplayDigest, string? Reason);
public sealed record PreviewResult(int Pages, string? Notice);
public sealed record DoneReport<T>(T Result);
public sealed record FailReport(string Code, bool Retry);
public sealed record ClaimRequest(string[] Kinds, int Wait);

public static class Contract
{
    public const int Schema = 1;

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
