using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Storage;

/// <summary>Q holds files nobody has checked. The others hold released files of one level each.</summary>
public enum Zone { Q, L1, L2, L3, L4, L5 }

/// <summary>VersionId is set only where a name can have several versions.</summary>
public sealed record StoredObject(string Key, long Size, DateTimeOffset ModifiedAt, string? VersionId);

public sealed class ObjectMissing(string key) : Exception($"Object {key} is not in this zone.");

/// <summary>
/// S3 storage. Settings come from Storage:Zones:{zone} and fall back to Storage, so each zone can
/// have its own server and key in production while development shares one.
/// </summary>
public sealed class ObjectStore(IConfiguration configuration) : IDisposable
{
    public const int PartSize = 8 * 1024 * 1024;
    readonly Dictionary<Zone, Place> places = Enum.GetValues<Zone>().ToDictionary(z => z, z => new Place($"Zones:{z}", z.ToString(), configuration.GetSection("Storage")));
    /// <summary>Daily audit summaries. Its bucket refuses to delete them, also for an administrator.</summary>
    readonly Place audit = new("Audit", "audit", configuration.GetSection("Storage"));

    public const string Audit = "audit";
    /// <summary>Every place that holds something, by name.</summary>
    public static IReadOnlyList<string> Places { get; } = [.. Enum.GetNames<Zone>(), Audit];

    sealed class Place
    {
        public readonly string Bucket;
        readonly Lazy<AmazonS3Client> client;
        public AmazonS3Client Client => client.Value;
        public bool Opened => client.IsValueCreated;

        public Place(string section, string name, IConfigurationSection storage)
        {
            string? Read(string key) => storage[$"{section}:{key}"] ?? storage[key];
            Bucket = storage[section + ":Bucket"] ?? "tracecase-" + name.ToLowerInvariant();
            client = new(() => new(new BasicAWSCredentials(Read("AccessKey"), Read("SecretKey")), new AmazonS3Config
            {
                ServiceURL = Read("Endpoint") ?? throw new InvalidOperationException("Storage:Endpoint is not set."),
                ForcePathStyle = true,
                // S3-compatible servers do not all accept the newer checksum trailers.
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            }));
        }
    }

    public static Zone ZoneOf(Level level) => (Zone)(int)level;

    /// <summary>For development and tests. In production the buckets are created with their own policies.</summary>
    public async Task CreateBuckets()
    {
        foreach (var place in places.Values.Append(audit))
            try { await place.Client.PutBucketAsync(new PutBucketRequest { BucketName = place.Bucket, ObjectLockEnabledForBucket = place == audit }); }
            catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
    }

    public async Task<string> Begin(Zone zone, string key) =>
        (await places[zone].Client.InitiateMultipartUploadAsync(places[zone].Bucket, key)).UploadId;

    /// <summary>The content must be seekable, because the request is signed before it is sent.</summary>
    public async Task<string> PutPart(Zone zone, string key, string uploadId, int number, Stream content) =>
        (await places[zone].Client.UploadPartAsync(new UploadPartRequest
        {
            BucketName = places[zone].Bucket, Key = key, UploadId = uploadId, PartNumber = number,
            InputStream = content, PartSize = content.Length,
        })).ETag;

    /// <summary>Safe to repeat: an upload that was already assembled at the expected size counts as done.</summary>
    public async Task Complete(Zone zone, string key, string uploadId, long size, IEnumerable<(int Number, string ETag)> parts)
    {
        var place = places[zone];
        try
        {
            await place.Client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = place.Bucket, Key = key, UploadId = uploadId,
                PartETags = [.. parts.OrderBy(p => p.Number).Select(p => new PartETag(p.Number, p.ETag))],
            });
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchUpload")
        {
            var found = await Guard(key, () => place.Client.GetObjectMetadataAsync(place.Bucket, key));
            if (found.ContentLength != size) throw;
        }
    }

    public async Task Abort(Zone zone, string key, string uploadId)
    {
        try { await places[zone].Client.AbortMultipartUploadAsync(places[zone].Bucket, key, uploadId); }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchUpload") { }
    }

    public async Task<Stream> Open(Zone zone, string key, CancellationToken stop = default) =>
        (await Guard(key, () => places[zone].Client.GetObjectAsync(places[zone].Bucket, key, stop))).ResponseStream;

    /// <summary>Returns the SHA-256 and the length of what was read from <paramref name="content"/>.</summary>
    public async Task<(string Sha256, long Size)> Write(Zone zone, string key, Stream content, CancellationToken stop = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(PartSize);
        string? upload = null;
        try
        {
            Task<int> Read() => content.ReadAtLeastAsync(buffer.AsMemory(0, PartSize), PartSize, throwOnEndOfStream: false, stop).AsTask();
            var read = await Read();
            hash.AppendData(buffer, 0, read);
            long size = read;
            if (read < PartSize)
            {
                // Most files are small. One request does what would take three.
                await places[zone].Client.PutObjectAsync(new() { BucketName = places[zone].Bucket, Key = key, InputStream = new MemoryStream(buffer, 0, read) }, stop);
                return (Convert.ToHexStringLower(hash.GetHashAndReset()), size);
            }
            upload = await Begin(zone, key);
            List<(int, string)> parts = [];
            for (; read > 0; size += read = await Read())
            {
                if (parts.Count > 0) hash.AppendData(buffer, 0, read);
                parts.Add((parts.Count + 1, await PutPart(zone, key, upload, parts.Count + 1, new MemoryStream(buffer, 0, read))));
            }
            await Complete(zone, key, upload, size, parts);
            return (Convert.ToHexStringLower(hash.GetHashAndReset()), size);
        }
        catch
        {
            if (upload is not null) await Abort(zone, key, upload);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Everything in one place, in order of name. In the audit bucket the oldest version of each name comes first.</summary>
    public async IAsyncEnumerable<StoredObject> All(string name, [EnumeratorCancellation] CancellationToken stop = default)
    {
        if (name != Audit)
        {
            var (place, next) = (places[Enum.Parse<Zone>(name)], (string?)null);
            do
            {
                var page = await place.Client.ListObjectsV2Async(new() { BucketName = place.Bucket, ContinuationToken = next }, stop);
                foreach (var o in page.S3Objects ?? []) yield return new(o.Key, o.Size ?? 0, o.LastModified!.Value.ToUniversalTime(), null);
                next = page.NextContinuationToken;
            } while (next is not null);
            yield break;
        }
        foreach (var first in await Firsts("", stop)) yield return new(first.Key, first.Size ?? 0, first.LastModified!.Value.ToUniversalTime(), first.VersionId);
    }

    public async Task<Stream> Open(string name, StoredObject one, CancellationToken stop = default)
    {
        var place = name == Audit ? audit : places[Enum.Parse<Zone>(name)];
        return (await Guard(one.Key, () => place.Client.GetObjectAsync(new GetObjectRequest { BucketName = place.Bucket, Key = one.Key, VersionId = one.VersionId }, stop))).ResponseStream;
    }

    public async Task<IReadOnlyList<string>> List(Zone zone, string prefix)
    {
        List<string> keys = [];
        string? next = null;
        do
        {
            var page = await places[zone].Client.ListObjectsV2Async(new() { BucketName = places[zone].Bucket, Prefix = prefix, ContinuationToken = next });
            keys.AddRange((page.S3Objects ?? []).Select(o => o.Key));
            next = page.NextContinuationToken;
        } while (next is not null);
        return keys;
    }

    public Task Delete(Zone zone, string key) => places[zone].Client.DeleteObjectAsync(places[zone].Bucket, key);

    /// <summary>Nobody can delete or replace this version before the date.</summary>
    public Task PutLocked(string key, byte[] content, DateTimeOffset until, CancellationToken stop = default) => audit.Client.PutObjectAsync(new()
    {
        BucketName = audit.Bucket, Key = key, InputStream = new MemoryStream(content), ContentType = "application/json",
        ObjectLockMode = ObjectLockMode.Compliance, ObjectLockRetainUntilDate = until.UtcDateTime, ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
    }, stop);

    /// <summary>The first version of each name, whatever was put on top of it later.</summary>
    public async Task<IReadOnlyList<(string Key, byte[] Content)>> Locked(string prefix, CancellationToken stop = default)
    {
        List<(string, byte[])> all = [];
        foreach (var first in await Firsts(prefix, stop))
        {
            using var found = await audit.Client.GetObjectAsync(audit.Bucket, first.Key, first.VersionId, stop);
            var content = new MemoryStream();
            await found.ResponseStream.CopyToAsync(content, stop);
            all.Add((first.Key, content.ToArray()));
        }
        return all;
    }

    async Task<IEnumerable<S3ObjectVersion>> Firsts(string prefix, CancellationToken stop)
    {
        List<S3ObjectVersion> versions = [];
        var request = new ListVersionsRequest { BucketName = audit.Bucket, Prefix = prefix };
        ListVersionsResponse page;
        do
        {
            page = await audit.Client.ListVersionsAsync(request, stop);
            versions.AddRange((page.Versions ?? []).Where(v => v.IsDeleteMarker != true));
            (request.KeyMarker, request.VersionIdMarker) = (page.NextKeyMarker, page.NextVersionIdMarker);
        } while (page.IsTruncated == true);
        // Listed newest first within a name, and the time alone may be equal.
        return versions.GroupBy(v => v.Key).Select(g => g.Last());
    }

    static async Task<T> Guard<T>(string key, Func<Task<T>> call)
    {
        try { return await call(); }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { throw new ObjectMissing(key); }
    }

    public void Dispose()
    {
        foreach (var place in places.Values.Append(audit).Where(p => p.Opened)) place.Client.Dispose();
    }
}
