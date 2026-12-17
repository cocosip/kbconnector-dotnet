using System.Diagnostics;
namespace KingbaseConnector.Protocol;

/// <summary>Small native MySQL session pool: bounded concurrent leases, reuse validation and clear semantics.</summary>
internal sealed class PgMySqlPool
{
    internal sealed class Entry(long generation, PgMySqlSession session)
    {
        internal readonly long Generation = generation;
        internal readonly PgMySqlSession Session = session;
        internal readonly long Created = Stopwatch.GetTimestamp();
        internal long IdleSince = Stopwatch.GetTimestamp();
        internal long CheckedAt = Stopwatch.GetTimestamp();
        internal bool Probing;
        internal TaskCompletionSource<object?>? ProbeDone;
    }

    internal sealed class Lease(PgMySqlPool pool, Entry entry)
    {
        int _returned;
        internal PgMySqlPool Pool => pool;
        internal PgMySqlSession Session => Volatile.Read(ref _returned) == 0 ? entry.Session : throw new ObjectDisposedException(nameof(Lease));
        internal Task ReturnAsync(bool canReset) => Interlocked.Exchange(ref _returned, 1) == 0 ? pool.ReturnAsync(entry, canReset) : Task.CompletedTask;
    }

    readonly object _sync = new();
    readonly SemaphoreSlim _slots;
    readonly Stack<Entry> _idle = new();
    readonly int _timeout;
    readonly int _idleLifetime;
    readonly int _lifetime;
    readonly int _minimum;
    readonly int _pruningInterval;
    readonly int _keepAlive;
    readonly int _commandTimeout;
    readonly System.Threading.Timer? _timer;
    readonly string _configuration;
    readonly KingbasePasswordProvider? _passwordProvider;
    long _generation;
    bool _disposed;
    bool _probing;
    bool _warming;

    internal PgMySqlPool(KingbaseConnectionStringBuilder settings, KingbasePasswordProvider? passwordProvider = null)
    {
        _configuration = settings.ConnectionString;
        _passwordProvider = passwordProvider;
        _slots = new SemaphoreSlim(settings.MaxPoolSize, settings.MaxPoolSize);
        _timeout = settings.Timeout;
        _idleLifetime = settings.ConnectionIdleLifetime;
        _lifetime = settings.ConnectionLifetime;
        _minimum = settings.MinPoolSize;
        _pruningInterval = settings.ConnectionPruningInterval;
        _keepAlive = settings.KeepAlive;
        _commandTimeout = settings.CommandTimeout;
        var cadence = _pruningInterval;
        if (_idleLifetime > 0 && _idleLifetime < cadence) cadence = _idleLifetime;
        if (_keepAlive > 0 && _keepAlive < cadence) cadence = _keepAlive;
        if (cadence > 0)
            _timer = new System.Threading.Timer(static state =>
            {
                if (((WeakReference<PgMySqlPool>)state!).TryGetTarget(out var pool)) pool.Prune();
            }, new WeakReference<PgMySqlPool>(this), TimeSpan.FromSeconds(cadence), TimeSpan.FromSeconds(cadence));
        if (_minimum > 0) StartWarmup();
    }

    void StartWarmup()
    {
        long generation;
        lock (_sync)
        {
            if (!NeedsWarmupLocked() || _warming) return;
            _warming = true;
            generation = _generation;
        }
        _ = WarmUpAsync(generation);
    }

    bool NeedsWarmupLocked() =>
        !_disposed && _minimum > 0 && _idle.Count < _minimum && _idle.Count < _slots.CurrentCount;

    bool CanWarmLocked(long generation) =>
        !_disposed && _generation == generation && _minimum > 0 && _idle.Count < _minimum && _idle.Count < _slots.CurrentCount;

    async Task WarmUpAsync(long generation)
    {
        var failed = false;
        try
        {
            using var deadline = _timeout > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(_timeout)) : null;
            var token = deadline?.Token ?? CancellationToken.None;
            while (true)
            {
                lock (_sync)
                {
                    if (!CanWarmLocked(generation)) return;
                }
                PgMySqlSession session;
                try { session = await PgMySqlConnector.OpenAsync(_configuration, token, _passwordProvider).ConfigureAwait(false); }
                catch { failed = true; return; }
                var keep = false;
                lock (_sync)
                {
                    if (CanWarmLocked(generation))
                    {
                        _idle.Push(new Entry(generation, session));
                        keep = true;
                    }
                }
                if (!keep) { session.Dispose(); return; }
            }
        }
        finally
        {
            var restart = false;
            lock (_sync)
            {
                _warming = false;
                if (!failed && _generation == generation && NeedsWarmupLocked())
                {
                    _warming = true;
                    restart = true;
                }
            }
            if (restart) _ = WarmUpAsync(_generation);
        }
    }

    internal async Task<Lease> RentAsync(CancellationToken caller)
    {
        var timeout = _timeout <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(_timeout);
        if (!await _slots.WaitAsync(timeout, caller).ConfigureAwait(false))
            throw new TimeoutException("The Kingbase pool wait timed out.");
        var slotHeld = true;
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                Entry? entry = null;
                Task? probeWait = null;
                var popped = false;
                lock (_sync)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlPool));
                    if (_idle.Count > 0)
                    {
                        var candidate = _idle.Peek();
                        if (candidate.Probing) probeWait = candidate.ProbeDone!.Task;
                        else
                        {
                            _idle.Pop();
                            popped = true;
                            if (Expired(candidate)) candidate.Session.Dispose();
                            else entry = candidate;
                        }
                    }
                }
                if (probeWait is not null)
                {
                    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (caller.Register(() => canceled.TrySetResult(true)))
                    {
                        if (await Task.WhenAny(probeWait, canceled.Task).ConfigureAwait(false) != probeWait)
                            throw new OperationCanceledException(caller);
                    }
                    await probeWait.ConfigureAwait(false);
                    continue;
                }
                if (entry is null && popped) continue;
                if (entry is not null)
                {
                    try { await ValidateAsync(entry.Session, caller).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (caller.IsCancellationRequested) { entry.Session.Dispose(); throw; }
                    catch { entry.Session.Dispose(); continue; }
                    slotHeld = false;
                    StartWarmup();
                    return new Lease(this, entry);
                }
                var remaining = _timeout <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(_timeout) - elapsed.Elapsed;
                if (_timeout > 0 && remaining <= TimeSpan.Zero) throw new TimeoutException("The Kingbase pooled opening timed out.");
                using var openDeadline = new CancellationTokenSource(remaining);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, openDeadline.Token);
                PgMySqlSession session;
                try { session = await PgMySqlConnector.OpenAsync(_configuration, linked.Token, _passwordProvider).ConfigureAwait(false); }
                catch (OperationCanceledException) when (openDeadline.IsCancellationRequested && !caller.IsCancellationRequested)
                { throw new TimeoutException("The Kingbase pooled opening timed out."); }
                if (_timeout > 0 && elapsed.Elapsed >= TimeSpan.FromSeconds(_timeout))
                {
                    session.Dispose();
                    throw new TimeoutException("The Kingbase pooled opening timed out.");
                }
                lock (_sync)
                {
                    if (_disposed) { session.Dispose(); throw new ObjectDisposedException(nameof(PgMySqlPool)); }
                    entry = new Entry(_generation, session);
                }
                slotHeld = false;
                StartWarmup();
                return new Lease(this, entry);
            }
        }
        finally
        {
            if (slotHeld) _slots.Release();
        }
    }

    static async Task ValidateAsync(PgMySqlSession session, CancellationToken token)
    {
        if (!session.IsUsable) throw new IOException("The idle MySQL session is no longer usable.");
        await session.ResetSessionAsync(token).ConfigureAwait(false);
        var results = await session.QueryManyAsync("SELECT 1", token).ConfigureAwait(false);
        if (results.Count != 1 || results[0].Columns.Count != 1 || results[0].RawRows.Count == 0 ||
            results[0].RawRows[0].Length != 1 || results[0].RawRows[0][0] is not { Length: 1 } value || value[0] != (byte)'1')
            throw new IOException("Invalid idle MySQL session validation.");
    }

    async Task ReturnAsync(Entry entry, bool canReset)
    {
        var dispose = false;
        lock (_sync)
        {
            if (_disposed || !canReset || entry.Generation != _generation || !entry.Session.IsUsable) dispose = true;
            else
            {
                entry.IdleSince = Stopwatch.GetTimestamp();
                entry.CheckedAt = entry.IdleSince;
                _idle.Push(entry);
            }
        }
        if (dispose) entry.Session.Dispose();
        _slots.Release();
        StartWarmup();
        await Task.CompletedTask;
    }

    internal void Clear()
    {
        List<Entry> idle;
        lock (_sync)
        {
            _generation++;
            idle = new List<Entry>(_idle);
            _idle.Clear();
        }
        foreach (var entry in idle) entry.Session.Dispose();
    }

    internal void Dispose()
    {
        lock (_sync) _disposed = true;
        Clear();
        _timer?.Dispose();
    }

    void Prune()
    {
        _ = ProbeIdleAsync();
        StartWarmup();
        List<Entry>? expired = null;
        List<Entry> toDispose;
        lock (_sync)
        {
            if (_disposed || _idle.Count == 0) return;
            var entries = _idle.ToArray();
            var keep = new List<Entry>(entries.Length);
            foreach (var entry in entries)
            {
                if (entry.Probing) keep.Add(entry);
                else if (keep.Count < _minimum) keep.Add(entry);
                else if (Expired(entry)) (expired ??= new List<Entry>()).Add(entry);
                else keep.Add(entry);
            }
            if (expired is null || expired.Count == 0) return;
            toDispose = expired;
            _idle.Clear();
            for (var i = keep.Count - 1; i >= 0; i--) _idle.Push(keep[i]);
        }
        foreach (var entry in toDispose) entry.Session.Dispose();
    }

    async Task ProbeIdleAsync()
    {
        if (_keepAlive <= 0) return;
        Entry? entry = null;
        TaskCompletionSource<object?>? completion = null;
        lock (_sync)
        {
            if (_disposed || _probing) return;
            foreach (var candidate in _idle)
            {
                if (candidate.Probing) return;
                if ((double)(Stopwatch.GetTimestamp() - candidate.CheckedAt) / Stopwatch.Frequency < _keepAlive) continue;
                entry = candidate;
                break;
            }
            if (entry is null) return;
            _probing = true;
            entry.Probing = true;
            completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.ProbeDone = completion;
        }
        var alive = false;
        try
        {
            if (entry.Session.IsUsable)
            {
                var seconds = _commandTimeout > 0 ? _commandTimeout : 30;
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(seconds, 86_400)));
                await ValidateAsync(entry.Session, budget.Token).ConfigureAwait(false);
                alive = entry.Session.IsUsable;
            }
        }
        catch { }
        lock (_sync)
        {
            entry.Probing = false;
            entry.ProbeDone = null;
            if (alive && !_disposed && entry.Generation == _generation) entry.CheckedAt = Stopwatch.GetTimestamp();
            else
            {
                alive = false;
                RemoveIdle(entry);
            }
            _probing = false;
            completion!.TrySetResult(null);
        }
        if (!alive) { try { entry.Session.Dispose(); } catch { } StartWarmup(); }
    }

    void RemoveIdle(Entry entry)
    {
        var entries = _idle.ToArray();
        _idle.Clear();
        for (var i = entries.Length - 1; i >= 0; i--)
            if (!ReferenceEquals(entries[i], entry)) _idle.Push(entries[i]);
    }

    bool Expired(Entry entry)
    {
        var now = Stopwatch.GetTimestamp();
        if (_idleLifetime > 0 && (double)(now - entry.IdleSince) / Stopwatch.Frequency >= _idleLifetime) return true;
        return _lifetime > 0 && (double)(now - entry.Created) / Stopwatch.Frequency >= _lifetime;
    }
}

internal static class PgMySqlPoolRegistry
{
    static readonly object Sync = new();
    static readonly Dictionary<string, PgMySqlPool> Pools = new(StringComparer.Ordinal);

    internal static Task<PgMySqlPool.Lease> RentAsync(KingbaseConnectionStringBuilder settings, CancellationToken token)
    {
        lock (Sync)
        {
            var key = settings.GetPoolKey();
            if (!Pools.TryGetValue(key, out var pool))
            {
                pool = new PgMySqlPool(settings);
                Pools.Add(key, pool);
            }
            return pool.RentAsync(token);
        }
    }

    internal static void Clear(KingbaseConnectionStringBuilder settings)
    {
        PgMySqlPool? pool;
        lock (Sync) Pools.TryGetValue(settings.GetPoolKey(), out pool);
        pool?.Clear();
    }

    internal static void ClearAll()
    {
        PgMySqlPool[] pools;
        lock (Sync) pools = Pools.Values.ToArray();
        foreach (var pool in pools) pool.Clear();
    }
}
