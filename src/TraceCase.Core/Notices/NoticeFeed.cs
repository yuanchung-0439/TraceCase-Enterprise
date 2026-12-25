using System.Collections.Concurrent;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TraceCase.Core.Notices;

/// <summary>
/// Tells open pages that something changed, never what. Listens on one database connection, whichever server
/// made the change. Pages reload their list when they connect, so a lost signal only costs time.
/// </summary>
public sealed class NoticeFeed(string url, ILogger<NoticeFeed> log) : IDisposable
{
    static readonly TimeSpan Ping = TimeSpan.FromSeconds(25), Longest = TimeSpan.FromMinutes(5);
    readonly ConcurrentDictionary<Guid, (Guid Person, ChannelWriter<bool> Signal)> open = new();
    readonly CancellationTokenSource closing = new();
    readonly TaskCompletionSource listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock starting = new();
    Task? loop;

    /// <summary>Ends after five minutes. The browser connects again, which also checks the session again.</summary>
    public async IAsyncEnumerable<SseItem<string>> Follow(Guid person, [EnumeratorCancellation] CancellationToken stop)
    {
        var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        var id = Guid.NewGuid();
        open[id] = (person, signal.Writer);
        try
        {
            lock (starting) loop ??= Task.Run(Listen, CancellationToken.None);
            await listening.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stop.IsCancellationRequested) yield break;
            signal.Reader.TryRead(out _); // The page reloads now anyway.
            yield return new("change");
            for (var end = Environment.TickCount64 + (long)Longest.TotalMilliseconds; Environment.TickCount64 < end;)
            {
                var changed = await Changed(signal.Reader, stop);
                if (stop.IsCancellationRequested) yield break;
                yield return changed ? new("change") : new("", "ping");
            }
        }
        finally { open.TryRemove(id, out _); }
    }

    static async Task<bool> Changed(ChannelReader<bool> signal, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Ping);
        try { return await signal.ReadAsync(limit.Token); }
        catch (OperationCanceledException) { return false; }
    }

    async Task Listen()
    {
        // The keep-alive notices a connection that died without a word.
        var direct = new NpgsqlConnectionStringBuilder(url) { Pooling = false, KeepAlive = 30 }.ConnectionString;
        while (!closing.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(direct);
                await connection.OpenAsync(closing.Token);
                connection.Notification += (_, e) => Signal(Guid.TryParse(e.Payload, out var person) ? person : null);
                await using (var listen = new NpgsqlCommand("listen notices", connection)) await listen.ExecuteNonQueryAsync(closing.Token);
                Signal(null); // Something may have happened while the connection was down.
                listening.TrySetResult();
                while (true) await connection.WaitAsync(closing.Token);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning(e, "Lost the connection that announces notices");
                await Task.Delay(TimeSpan.FromSeconds(2), closing.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    void Signal(Guid? person)
    {
        foreach (var (_, page) in open)
            if (person is null || page.Person == person) page.Signal.TryWrite(true);
    }

    public void Dispose() => closing.Cancel();
}
