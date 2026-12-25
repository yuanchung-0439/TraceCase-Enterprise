using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace TraceCase.Core.Audit;

/// <summary>How far the events were sent. One row.</summary>
public sealed class AuditExportState
{
    public int Id { get; init; } = 1;
    public long Position { get; set; }
}

/// <summary>
/// Sends events to a SIEM in the order of the chain, one JSON object per line. The place is stored after the other
/// side confirmed, so a lost answer repeats a batch and nothing is left out. The position tells repeated ones apart.
/// </summary>
public sealed class AuditExport(TraceDb db, HttpClient http, IConfiguration configuration)
{
    const int Batch = 500;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Sends everything that waits and returns how many events that were.</summary>
    public async Task<int> Push(CancellationToken stop = default)
    {
        if (configuration["Siem:Url"] is not { Length: > 0 } url) return 0;
        for (var sent = 0; ;)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(stop);
            if (!(await db.Database.SqlQuery<bool>($"""select pg_try_advisory_xact_lock({Locks.AuditExport}) as "Value" """).ToListAsync(stop)).Single()) return sent;
            var state = await db.AuditExportStates.SingleOrDefaultAsync(stop) ?? db.Add(new AuditExportState()).Entity;
            var rows = await db.AuditLinks.Where(l => l.Position > state.Position).OrderBy(l => l.Position).Take(Batch)
                .Join(db.AuditEvents, l => l.EventId, e => e.Id, (l, e) => new { l.Position, Hash = l.Hash, Event = e }).OrderBy(x => x.Position).AsNoTracking().ToListAsync(stop);
            if (rows.Count == 0) return sent;
            var lines = new StringBuilder();
            foreach (var row in rows)
                lines.Append(JsonSerializer.Serialize(new
                {
                    row.Position, Hash = Convert.ToHexStringLower(row.Hash), row.Event.At, row.Event.RequestId, row.Event.PolicyRevision, row.Event.ActorId, row.Event.Action, row.Event.Result,
                    row.Event.SpaceId, row.Event.DocumentId, row.Event.VersionId, row.Event.Detail,
                }, Json)).Append('\n');
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(lines.ToString(), Encoding.UTF8, "application/x-ndjson") };
            if (configuration["Siem:Token"] is { Length: > 0 } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using (var answer = await http.SendAsync(request, stop)) answer.EnsureSuccessStatusCode();
            state.Position = rows[^1].Position;
            await db.SaveChangesAsync(stop);
            await tx.CommitAsync(stop);
            sent += rows.Count;
        }
    }
}
