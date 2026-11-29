namespace Tether.Identity.Account;

/// <summary>
/// Contract section 5, the export's in-process limits on top of its per-minute bucket: 1 export in flight per user, <see cref="ExportOptions.InFlightTotal"/>
/// in flight in total (single replica, ADR-020d), and <see cref="ExportOptions.PerHour"/> started per rolling hour per user. Reset on restart.
/// Checked after the body (contract section 1 step 8, section 4 "before the first byte: the per-user limits"); an export that got a slot
/// counts towards the hour whatever its outcome, because it opened a snapshot. Each refusal carries the seconds until a slot can free up, for
/// <c>Retry-After</c>. Holds only user ids in memory, never logs them.
/// </summary>
internal sealed class ExportLimiter(ExportOptions options, TimeProvider clock)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DateTimeOffset> _running = new();   // user -> started
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _started = new();

    public enum Refusal { None, UserInFlight, PerHour, TotalInFlight }

    public readonly record struct Decision(IDisposable? Lease, Refusal Refusal, int RetryAfterSeconds);

    public Decision TryAcquire(Guid userId)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (_running.TryGetValue(userId, out var mine))
                return new(null, Refusal.UserInFlight, Seconds(mine + options.Budget - now));

            var starts = _started.TryGetValue(userId, out var q) ? q : null;
            if (starts is not null)
            {
                while (starts.Count > 0 && starts.Peek() + Hour <= now) starts.Dequeue();
                if (starts.Count >= options.PerHour) return new(null, Refusal.PerHour, Seconds(starts.Peek() + Hour - now));
            }

            if (_running.Count >= options.InFlightTotal)
                return new(null, Refusal.TotalInFlight, Seconds(_running.Values.Min() + options.Budget - now));

            _running[userId] = now;
            if (starts is null) _started[userId] = starts = new Queue<DateTimeOffset>();
            starts.Enqueue(now);
            return new(new Lease(this, userId), Refusal.None, 0);
        }
    }

    /// <summary>For tests: how many exports hold a slot now.</summary>
    public int InFlight { get { lock (_gate) return _running.Count; } }

    private static int Seconds(TimeSpan left) => (int)Math.Clamp(Math.Ceiling(left.TotalSeconds), 1, 3600);

    private void Release(Guid userId)
    {
        lock (_gate)
        {
            _running.Remove(userId);
            // forget users whose hour has passed, so the map does not grow with every user who ever exported
            var now = clock.GetUtcNow();
            foreach (var (user, q) in _started.ToList())
            {
                while (q.Count > 0 && q.Peek() + Hour <= now) q.Dequeue();
                if (q.Count == 0 && !_running.ContainsKey(user)) _started.Remove(user);
            }
        }
    }

    private sealed class Lease(ExportLimiter owner, Guid userId) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(userId); }
    }
}
