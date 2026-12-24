using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Directory;
using TraceCase.Core.Security;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Audit;

/// <summary>One event's place in the chain. Each hash covers the one before it, so no event can change alone.</summary>
public sealed class AuditLink
{
    public required long Position { get; init; }
    public required long EventId { get; init; }
    public required byte[] Hash { get; init; }
}

/// <summary>A day's summary, kept in storage that refuses to delete it. This row only says that it was made.</summary>
public sealed class AuditSeal
{
    public required DateOnly Day { get; init; }
    public required long Position { get; init; }
    public required byte[] Hash { get; init; }
    public required string ObjectKey { get; init; }
    public required DateTimeOffset At { get; init; }
    /// <summary>Null when there was no company certificate to sign with.</summary>
    public DateTimeOffset? SignedAt { get; init; }
}

public sealed record AuditCheck(bool Ok, long Position, byte[] Hash, IReadOnlyList<string> Problems, IReadOnlyList<string> Known);

/// <summary>
/// Links every audit event to the one before, in the order they became visible, not by number, because an event
/// can commit after a later one. Finds what someone with full rights over the database changed.
/// shortcut: what is cut from the end between two daily summaries cannot be told apart. Send events to a SIEM to close that gap.
/// </summary>
public sealed class AuditChain(TraceDb db, ObjectStore objects, CompanySigner signer, SignatureKeys keys, SecurityCases cases, OrganizationCalendar calendar, IConfiguration configuration, ILogger<AuditChain> log)
{
    const int Batch = 5000, MostProblems = 20;
    /// <summary>Far longer than any request holds its transaction open.</summary>
    static readonly TimeSpan Late = TimeSpan.FromHours(1);
    static readonly byte[] Start = new byte[32];
    public int LockDays => configuration.GetValue("Audit:LockDays", 2555);

    sealed record Row(long? Position, long EventId, byte[]? Hash, long? Id, DateTimeOffset? At, string? RequestId, int? PolicyRevision, Guid? ActorId, string? Action, string? Result, Guid? SpaceId, Guid? DocumentId, Guid? VersionId, string? Detail);
    sealed record Summary(DateOnly Day, long Position, string Hash, DateTimeOffset At, IReadOnlyList<string> KnownProblems);
    sealed record Stored(string Summary, string? Signature);

    /// <summary>Adds what is not linked yet and returns how many that were. Runs every minute on every server.</summary>
    public async Task<int> Extend(CancellationToken stop = default)
    {
        var added = 0;
        while (true)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(stop);
            await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.AuditChain})", stop);
            var last = await db.AuditLinks.AsNoTracking().OrderByDescending(l => l.Position).FirstOrDefaultAsync(stop);
            var since = last is null ? null : await db.AuditEvents.Where(e => e.Id == last.EventId).Select(e => (DateTimeOffset?)e.At).SingleOrDefaultAsync(stop) - Late;
            var from = (last is null ? 0 : await db.AuditLinks.MaxAsync(l => l.EventId, stop)) - 100_000;
            // An event far older than the end of the chain did not come from this platform. Verify reports it.
            var rows = await db.Database.SqlQuery<Row>($"""
                select null::bigint as position, e.id as event_id, null::bytea as hash, e.id, e.at, e.request_id, e.policy_revision, e.actor_id, e.action, e.result, e.space_id, e.document_id, e.version_id, e.detail::text as detail
                from audit_events e where e.id > {from} and ({since}::timestamptz is null or e.at >= {since}) and not exists (select 1 from audit_links l where l.event_id = e.id)
                order by e.id limit {Batch}
                """).ToListAsync(stop);
            var (position, hash) = (last?.Position ?? 0, last?.Hash ?? Start);
            foreach (var row in rows) db.AuditLinks.Add(new() { Position = ++position, EventId = row.EventId, Hash = hash = Link(hash, row) });
            await db.SaveChangesAsync(stop);
            await tx.CommitAsync(stop);
            added += rows.Count;
            if (rows.Count < Batch) return added;
        }
    }

    /// <summary>SHA-256 over the hash before and each field as a four-byte length and its text. An absent field has the length -1.</summary>
    static byte[] Link(byte[] before, Row e)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(before);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[]
        {
            e.EventId.ToString(CultureInfo.InvariantCulture), (e.At!.Value.UtcTicks / 10).ToString(CultureInfo.InvariantCulture), e.RequestId, e.PolicyRevision?.ToString(CultureInfo.InvariantCulture),
            e.ActorId?.ToString("n"), e.Action, e.Result, e.SpaceId?.ToString("n"), e.DocumentId?.ToString("n"), e.VersionId?.ToString("n"), e.Detail,
        })
        {
            var bytes = field is null ? null : Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes?.Length ?? -1);
            hash.AppendData(length);
            hash.AppendData(bytes ?? []);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>Reads everything again and compares it with the chain and with every sealed summary.</summary>
    public async Task<AuditCheck> Verify(CancellationToken stop = default)
    {
        List<string> problems = [];
        void Found(string problem) { if (problems.Count < 1000) problems.Add(problem); }
        var seals = await Seals(Found, stop);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
        var (position, hash) = (0L, Start);
        var rows = db.Database.SqlQuery<Row>($"""
            select l.position, l.event_id, l.hash, e.id, e.at, e.request_id, e.policy_revision, e.actor_id, e.action, e.result, e.space_id, e.document_id, e.version_id, e.detail::text as detail
            from audit_links l left join audit_events e on e.id = l.event_id order by l.position
            """).AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(stop))
        {
            if (row.Position != position + 1) Found($"第 {position + 1} 筆到第 {row.Position - 1} 筆紀錄的鏈結已被移除。");
            else if (row.Id is null) Found($"第 {row.Position} 筆紀錄（事件 {row.EventId}）已被刪除。");
            else if (!Link(hash, row).AsSpan().SequenceEqual(row.Hash)) Found($"第 {row.Position} 筆紀錄（事件 {row.EventId}）的內容已被修改。");
            (position, hash) = (row.Position!.Value, row.Hash!);
            if (seals.Remove(position, out var sealedThere))
                foreach (var one in sealedThere)
                    if (one.Hash != Convert.ToHexStringLower(hash)) Found($"{one.Day:yyyy-MM-dd} 封存的第 {position} 筆與目前的紀錄不符。");
        }
        foreach (var one in seals.Values.SelectMany(s => s).OrderBy(s => s.Day))
            if (one.Position > position) Found($"{one.Day:yyyy-MM-dd} 封存時有 {one.Position} 筆紀錄，目前只剩 {position} 筆。");
        var ended = await db.AuditEvents.Where(e => db.AuditLinks.Any(l => l.Position == position && l.EventId == e.Id)).Select(e => (DateTimeOffset?)e.At).SingleOrDefaultAsync(stop) - Late;
        foreach (var id in await db.AuditEvents.Where(e => e.At < ended && !db.AuditLinks.Any(l => l.EventId == e.Id)).OrderBy(e => e.Id).Select(e => e.Id).Take(1000).ToListAsync(stop))
            Found($"事件 {id} 是事後插入的。");

        var judged = (await db.SecurityCases.Where(c => c.Kind == CaseKind.AuditChain && c.State == CaseState.Closed).Select(c => c.Detail!).ToListAsync(stop)).SelectMany(d => d.Split('\n')).ToHashSet();
        var open = problems.Where(p => !judged.Contains(p)).ToList();
        return new(open.Count == 0, position, hash, open, [.. problems.Where(judged.Contains)]);
    }

    async Task<Dictionary<long, List<Summary>>> Seals(Action<string> found, CancellationToken stop)
    {
        Dictionary<long, List<Summary>> all = [];
        foreach (var (key, content) in await objects.Locked("seals/", stop))
        {
            Summary summary;
            try { summary = JsonSerializer.Deserialize<Summary>(JsonSerializer.Deserialize<Stored>(content, JsonSerializerOptions.Web)!.Summary, JsonSerializerOptions.Web)!; }
            catch (Exception e) when (e is JsonException or ArgumentNullException)
            {
                found($"封存檔 {key} 無法讀取。");
                continue;
            }
            if (!all.TryGetValue(summary.Position, out var same)) all[summary.Position] = same = [];
            same.Add(summary);
        }
        return all;
    }

    /// <summary>Once a day: checks everything, then signs and locks away where the chain stands. True when this call made the summary.</summary>
    public async Task<bool> Seal(CancellationToken stop = default)
    {
        var day = calendar.Today;
        if (await db.AuditSeals.AnyAsync(s => s.Day == day, stop)) return false;
        await Extend(stop);
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        if (!(await db.Database.SqlQuery<bool>($"""select pg_try_advisory_xact_lock({Locks.AuditSeal}) as "Value" """).ToListAsync(stop)).Single()
            || await db.AuditSeals.AnyAsync(s => s.Day == day, stop)) return false;
        var check = await Verify(stop);
        if (!check.Ok)
        {
            await Report(check, stop);
            await tx.CommitAsync(stop);
            return false;
        }
        var (now, key) = (calendar.Now, $"seals/{day:yyyy-MM-dd}.json");
        var summary = JsonSerializer.Serialize(new Summary(day, check.Position, Convert.ToHexStringLower(check.Hash), now, check.Known), JsonSerializerOptions.Web);
        byte[]? signature = null;
        if (keys.Ready)
            try { signature = await signer.Detached(Encoding.UTF8.GetBytes(summary), stop); }
            catch (SealRefused refused) { log.LogWarning("The audit summary of {Day} is not signed: {Code}", day, refused.Code); }
        await objects.PutLocked(key, JsonSerializer.SerializeToUtf8Bytes(new Stored(summary, signature is null ? null : Convert.ToBase64String(signature)), JsonSerializerOptions.Web),
            now.AddDays(LockDays), stop);
        db.AuditSeals.Add(new() { Day = day, Position = check.Position, Hash = check.Hash, ObjectKey = key, At = now, SignedAt = signature is null ? null : now });
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
        return true;
    }

    /// <summary>Once two people have closed the case, the same findings no longer stop the daily summary.</summary>
    async Task Report(AuditCheck check, CancellationToken stop)
    {
        log.LogError("The audit log does not match its chain: {Problems}", string.Join(" ", check.Problems.Take(MostProblems)));
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.Alerts})", stop);
        var detail = string.Join('\n', check.Problems.Take(MostProblems));
        if (await db.SecurityCases.SingleOrDefaultAsync(c => c.Kind == CaseKind.AuditChain && c.State != CaseState.Closed, stop) is { } open)
        {
            // While the conclusion is being reviewed, the findings it is about must stay the same.
            if (open.State == CaseState.Open && open.Detail != detail) (open.Detail, open.Count, open.LastAt) = (detail, check.Problems.Count, calendar.Now);
        }
        else await cases.Open(CaseKind.AuditChain, null, check.Problems.Count, detail);
        await db.SaveChangesAsync(stop);
    }
}
