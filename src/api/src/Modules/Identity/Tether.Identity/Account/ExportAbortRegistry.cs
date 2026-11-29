using System.Collections.Concurrent;

namespace Tether.Identity.Account;

/// <summary>
/// Contract section 4 last line: "An erasure of the same user aborts an export in flight." <see cref="ExportService"/> registers each running
/// export here (a cancellation source of its own, linked into its budget); erasure calls <see cref="AbortUser"/> after its commit, which ends the export's stream without
/// the end record. In-process, like the other registries (single replica, ADR-020d).
/// </summary>
internal sealed class ExportAbortRegistry
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<CancellationTokenSource, byte>> _running = new();

    /// <summary>Registers a running export of <paramref name="userId"/>; dispose the result when the export ends.</summary>
    public IDisposable Register(Guid userId, CancellationTokenSource export)
    {
        _running.GetOrAdd(userId, _ => new()).TryAdd(export, 0);
        return new Registration(this, userId, export);
    }

    /// <summary>Cancels every export of the user that is still running. Returns how many were cancelled. Never throws.</summary>
    public int AbortUser(Guid userId)
    {
        if (!_running.TryGetValue(userId, out var set)) return 0;
        var n = 0;
        foreach (var cts in set.Keys)
        {
            try { cts.Cancel(); n++; }
            catch (ObjectDisposedException) { /* the export finished in the meantime */ }
            catch (AggregateException) { /* a cancellation callback threw; the export is cancelled anyway */ n++; }
        }
        return n;
    }

    private void Unregister(Guid userId, CancellationTokenSource export)
    {
        if (!_running.TryGetValue(userId, out var set)) return;
        set.TryRemove(export, out _);
        if (set.IsEmpty) _running.TryRemove(new KeyValuePair<Guid, ConcurrentDictionary<CancellationTokenSource, byte>>(userId, set));
    }

    private sealed class Registration(ExportAbortRegistry owner, Guid userId, CancellationTokenSource export) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Unregister(userId, export); }
    }
}
