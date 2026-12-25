using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Import;

public sealed record OldIdentity(string Issuer, string Sub);
public sealed record OldPerson(string Login, string Name, string? Unit, string? Role, bool Active, OldIdentity? Subject);
public sealed record OldDepartment(string Code, string Name);
public sealed record OldVersion(int Number, string Sha256, long Size, Level Level, bool Opaque, DateTimeOffset? At, JsonElement Findings);
public sealed record OldDocument(long Id, string Owner, string Name, string Folder, bool Locked, bool Trashed, int Version, string[] Readers, OldVersion[] Versions);
public sealed record OldSkipped(long Id, string Owner, string Name, string Why);

/// <summary>
/// What enterprise/export.py wrote. The digest of the manifest is given by hand, and the manifest names the digest of
/// every list, so nothing can be changed on the way. Each content file carries its digest as its name.
/// </summary>
public sealed partial class Package
{
    static readonly string[] Lists = ["people.jsonl", "departments.jsonl", "documents.jsonl", "events.jsonl", "receipts.jsonl", "skipped.jsonl", "left.json", "signing.pub"];
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    readonly string folder;

    public string Digest { get; }
    /// <summary>The same for every package of one old platform, so a second import finds what the first one made.</summary>
    public string Source { get; }
    public IReadOnlyList<OldPerson> People { get; }
    public IReadOnlyList<OldDepartment> Departments { get; }
    public IReadOnlyList<OldDocument> Documents { get; }
    public IReadOnlyList<OldSkipped> Skipped { get; }

    public Package(string folder, string digest)
    {
        this.folder = folder;
        var manifest = Read("manifest.json");
        Digest = Convert.ToHexStringLower(SHA256.HashData(manifest));
        if (!string.Equals(Digest, digest.Trim(), StringComparison.OrdinalIgnoreCase))
            throw Bad("清單摘要和匯出時顯示的不同。這不是同一個資料夾，或 manifest.json 被改過。");
        try
        {
            using var parsed = JsonDocument.Parse(manifest);
            var payload = parsed.RootElement.GetProperty("payload");
            if (payload.GetProperty("schema").GetString() != "tracecase-export/1") throw Bad("這個匯出格式不是目前支援的版本。");
            var digests = payload.GetProperty("files").EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetString());
            foreach (var name in Lists)
                if (!digests.TryGetValue(name, out var expected) || Convert.ToHexStringLower(SHA256.HashData(Read(name))) != expected) throw Bad($"{name} 的內容和清單不符。");
            Source = Convert.ToHexStringLower(SHA256.HashData(Read("signing.pub")));
            (People, Departments, Documents, Skipped) = ([.. Rows<OldPerson>("people.jsonl")], [.. Rows<OldDepartment>("departments.jsonl")], [.. Rows<OldDocument>("documents.jsonl")], [.. Rows<OldSkipped>("skipped.jsonl")]);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { throw Bad("清單的格式不正確：" + e.Message); }
        foreach (var d in Documents)
            if (d.Versions.Length == 0 || d.Versions.Any(v => !Sha256().IsMatch(v.Sha256) || v.Level is < Level.L1 or > Level.L4) || d.Versions.Any(v => v.Number < 1)
                || d.Versions.DistinctBy(v => v.Number).Count() != d.Versions.Length || d.Versions.All(v => v.Number != d.Version))
                throw Bad($"文件「{d.Name}」（舊編號 {d.Id}）的版本資料不正確。");
    }

    /// <summary>The lists to keep for good, with the key that proves the old receipts.</summary>
    // shortcut: each list is read into memory whole, so one over 2 GB fails. Split events.jsonl when an old platform has more than some five million events.
    public IEnumerable<(string Name, byte[] Content)> Evidence => Lists.Prepend("manifest.json").Select(name => (name, Read(name)));

    public Stream Open(OldVersion version) => File.OpenRead(Path.Combine(folder, "files", version.Sha256));

    /// <summary>Old events stay as they are. There can be millions, so they are read one by one.</summary>
    public IEnumerable<JsonDocument> Events() => Lines("events.jsonl").Select(l => JsonDocument.Parse(l));

    IEnumerable<T> Rows<T>(string name) => Lines(name).Select(l => JsonSerializer.Deserialize<T>(l, Json) ?? throw new JsonException(name));
    IEnumerable<string> Lines(string name) => File.ReadLines(Path.Combine(folder, name)).Where(l => l.Length > 0);

    byte[] Read(string name)
    {
        try { return File.ReadAllBytes(Path.Combine(folder, name)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw Bad($"缺少 {name}。匯出可能沒有完成。"); }
        catch (UnauthorizedAccessException) { throw Bad($"沒有權限讀取 {name}。請把整個匯出資料夾的擁有者改成 1654 再執行。"); }
    }

    /// <summary>The same old thing always gets the same new number. That is how a repeated import finds what is there.</summary>
    public Guid IdOf(string kind, object old) => new(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Source}\n{kind}\n{old}")).AsSpan(0, 16));

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] private static partial Regex Sha256();

    static Fault Bad(string message) => new("bad_package", message, 422);
}
