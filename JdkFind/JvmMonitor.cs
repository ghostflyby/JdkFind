using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace JdkFind;

/// <summary>
///     A long-running view of the machine's JVMs, shared by any number of
///     subscribers. The monitor scans once when it starts — on the first
///     <see cref="WatchAsync" /> or <see cref="StartAsync" /> — and rescans on
///     its poll interval, when a watched directory reports a change, on
///     <see cref="RequestRefresh" /> and when the finder is replaced through
///     <see cref="UpdateFinder" />. Every scan publishes one snapshot to every
///     subscriber: each <see cref="WatchAsync" /> stream receives the current
///     state first and then one <see cref="JvmUpdate" /> per scan, with deltas
///     relative to the update before it, so a slow consumer observes fewer, later
///     snapshots rather than a growing queue.
///     A scan walks the directories and reads the release files; the runtime
///     probe — one java process per installation — runs only for installations
///     that appeared, changed or failed to probe last time. A scan that throws
///     does not end monitoring: the failure is reported and the next trigger
///     retries. The monitor runs until <see cref="DisposeAsync" />, which ends
///     every stream gracefully.
/// </summary>
public sealed class JvmMonitor : IAsyncDisposable
{
    private static readonly TimeSpan MaxInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly JvmMonitorOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _quietDelay;
    private readonly Func<Action, IDirectoryWatcher>? _watcherFactory;
    private readonly object _sync = new();
    private readonly List<Channel<IReadOnlyList<Jvm>>> _subscriptions = [];
    private readonly AsyncSignal _signal = new();
    private readonly JvmProbeCache _probeCache = new();
    private JdkFinder _finder;
    private IReadOnlyList<Jvm> _current = [];
    private bool _hasCurrent;
    private Exception? _lastError;
    private long _activity;
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private bool _loopEnding;
    private TaskCompletionSource _firstScan = NewFirstScan();
    private volatile bool _disposed;

    /// <summary>Creates a monitor over <paramref name="finder" />. Nothing runs
    /// until <see cref="WatchAsync" /> or <see cref="StartAsync" />.</summary>
    public JvmMonitor(JdkFinder finder, JvmMonitorOptions? options = null)
        : this(finder, options, static (interval, token) => Task.Delay(interval, token),
            onChange => new FileSystemDirectoryWatcher(onChange))
    {
    }

    internal JvmMonitor(
        JdkFinder finder,
        JvmMonitorOptions? options,
        Func<TimeSpan, CancellationToken, Task> quietDelay,
        Func<Action, IDirectoryWatcher>? watcherFactory)
    {
        ArgumentNullException.ThrowIfNull(finder);
        ArgumentNullException.ThrowIfNull(quietDelay);
        _finder = finder;
        _options = options ?? new JvmMonitorOptions();
        _quietDelay = quietDelay;
        _watcherFactory = watcherFactory;

        if (_options.PollInterval > MaxInterval)
            throw new ArgumentOutOfRangeException(nameof(options), _options.PollInterval,
                "The poll interval is too long for the system timer.");
        if (_options.SettleInterval > MaxInterval)
            throw new ArgumentOutOfRangeException(nameof(options), _options.SettleInterval,
                "The settle interval is too long for the system timer.");
    }

    /// <summary>The most recent snapshot, in discovery order. Empty before the
    /// first scan completed.</summary>
    public IReadOnlyList<Jvm> Current => Volatile.Read(ref _current);

    /// <summary>The error that failed the most recent scan, or null when it
    /// succeeded.</summary>
    public Exception? LastError => Volatile.Read(ref _lastError);

    /// <summary>Raised when a scan fails. Monitoring continues and the next
    /// trigger retries. Exceptions thrown by handlers are swallowed: a faulty
    /// handler must not end monitoring.</summary>
    public event EventHandler<JvmScanFailedEventArgs>? ScanFailed;

    /// <summary>
    ///     Starts the monitor when it is not running and completes once the
    ///     initial scan has finished, successfully or not. <see cref="WatchAsync" />
    ///     starts the monitor on its own; this is for callers that want the first
    ///     scan done before they subscribe, or a hosted-service style start.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        Task firstScan;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StartLocked();
            firstScan = _firstScan.Task;
        }

        await firstScan.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Streams updates until <paramref name="cancellationToken" /> is
    ///     cancelled or the monitor is disposed. The first item is the current
    ///     state, so its <see cref="JvmUpdate.Added" /> list contains every visible
    ///     installation; after that comes one item per scan. Updates are
    ///     conflated to the latest: a consumer that falls behind receives fewer,
    ///     later updates with deltas relative to the last update it received.
    ///     Disposing the enumerator ends the subscription.
    /// </summary>
    public async IAsyncEnumerable<JvmUpdate> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var subscription = Subscribe();
        try
        {
            var previous = (IReadOnlyList<Jvm>)[];
            await foreach (var snapshot in subscription.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var update = JvmDiff.Compute(previous, snapshot);
                previous = update.Snapshot;
                yield return update;
            }
        }
        finally
        {
            Unsubscribe(subscription);
        }
    }

    /// <summary>
    ///     Requests a scan; repeated requests collapse into one pending scan. The
    ///     scan still waits for the file system to settle
    ///     (<see cref="JvmMonitorOptions.SettleInterval" />).
    /// </summary>
    public void RequestRefresh()
    {
        if (!_disposed)
            _signal.Pulse();
    }

    /// <summary>
    ///     Replaces the finder future scans use and triggers one — the input-side
    ///     hook for callers that own the environment and therefore know when it
    ///     changed, since a <see cref="JdkFinder" /> reads its environment when it
    ///     is built. Sources that disappear and appear surface through
    ///     <see cref="JvmUpdate.Removed" /> and <see cref="JvmUpdate.Added" />, a
    ///     home reported differently through <see cref="JvmUpdate.Changed" />, and
    ///     a new source order through the order of <see cref="JvmUpdate.Snapshot" />.
    /// </summary>
    public void UpdateFinder(JdkFinder finder)
    {
        ArgumentNullException.ThrowIfNull(finder);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _finder, finder);
        RequestRefresh();
    }

    /// <summary>
    ///     Stops the monitor. Every active <see cref="WatchAsync" /> stream ends
    ///     gracefully after the scan in flight completes; <see cref="Current" />
    ///     stays readable. Idempotent, and harmless before the monitor started.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? stop;
        Task? loop;
        lock (_sync)
        {
            _disposed = true;
            foreach (var subscription in _subscriptions)
                subscription.Writer.TryComplete();
            _subscriptions.Clear();
            stop = _stop;
            loop = _loop;
        }

        if (loop is null)
            return;

        // Cancelled outside the lock: the loop's shutdown path takes it too.
        stop?.Cancel();
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The loop was told to stop.
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_stop, stop))
                    _stop = null;
            }

            stop?.Dispose();
        }
    }

    private Channel<IReadOnlyList<Jvm>> Subscribe()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StartLocked();

            var subscription = Channel.CreateBounded<IReadOnlyList<Jvm>>(new BoundedChannelOptions(1)
            {
                // A subscriber that falls behind keeps the newest snapshot only.
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

            // A late subscriber starts from the current state rather than
            // waiting for the next scan.
            if (_hasCurrent)
                subscription.Writer.TryWrite(_current);
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    private void Unsubscribe(Channel<IReadOnlyList<Jvm>> subscription)
    {
        lock (_sync)
        {
            _subscriptions.Remove(subscription);
            subscription.Writer.TryComplete();
        }
    }

    /// <summary>Callers hold <see cref="_sync" />.</summary>
    private void StartLocked()
    {
        // A loop that is ending cannot serve the new subscriber; a fresh one starts.
        if (_loop is { IsCompleted: false } && !_loopEnding)
            return;

        _loopEnding = false;
        _firstScan = NewFirstScan();
        var stop = new CancellationTokenSource();
        _stop = stop;
        _loop = Task.Run(() => RunAsync(stop.Token));
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var watcher = _options.WatchFileSystem ? _watcherFactory?.Invoke(OnFileActivity) : null;
        Task? pump = null;
        try
        {
            // Requests made before the start are satisfied by the initial scan.
            _signal.Drain();
            await ScanAsync(watcher, cancellationToken).ConfigureAwait(false);
            _firstScan.TrySetResult();

            if (_options.PollInterval > TimeSpan.Zero)
                pump = PumpAsync(_options.PollInterval, cancellationToken);

            while (true)
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);

                // An installation is written in bursts; wait until the burst has
                // been quiet for the settle window so the scan cannot probe a
                // half-replaced home.
                await WaitForQuietAsync(cancellationToken).ConfigureAwait(false);

                // Everything requested until now is satisfied by this scan; a
                // request arriving during it triggers the next one.
                _signal.Drain();
                await ScanAsync(watcher, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped by DisposeAsync.
        }
        finally
        {
            // The pump owns its timer and observes the cancellation there; it is
            // awaited before the subscriptions end so no pulse outlives the loop.
            if (pump is not null)
            {
                try
                {
                    await pump.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Shutdown.
                }
            }

            _firstScan.TrySetResult();
            EndSubscriptions();
        }
    }

    private async Task ScanAsync(IDirectoryWatcher? watcher, CancellationToken cancellationToken)
    {
        IReadOnlyList<Jvm> snapshot;
        var finder = Volatile.Read(ref _finder);
        try
        {
            // The directory walk is cheap; the runtime probe runs for what
            // changed only.
            var scanned = await (finder with { ProbeRuntimeProperties = false })
                .LocateAsync(cancellationToken).ConfigureAwait(false);
            snapshot = await _probeCache.ResolveAsync(scanned, finder, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A throwing provider must not end monitoring; the next trigger retries.
            RecordFailure(exception);
            return;
        }

        Volatile.Write(ref _lastError, null);
        watcher?.Watch(GetWatchDirectories(snapshot));
        Publish(snapshot);
    }

    /// <summary>The directories to watch for a snapshot, in snapshot order, each
    /// listed once.</summary>
    private static string[] GetWatchDirectories(IReadOnlyList<Jvm> snapshot)
    {
        var directories = new List<string>();
        var seen = new HashSet<string>(PathComparison.Comparer);
        foreach (var jvm in snapshot)
            foreach (var directory in JavaHomeLayout.GetWatchDirectories(jvm.Home.FullName))
                if (seen.Add(directory))
                    directories.Add(directory);

        return [.. directories];
    }

    private void Publish(IReadOnlyList<Jvm> snapshot)
    {
        lock (_sync)
        {
            Volatile.Write(ref _current, snapshot);
            _hasCurrent = true;
            foreach (var subscription in _subscriptions)
                subscription.Writer.TryWrite(snapshot);
        }
    }

    private void EndSubscriptions()
    {
        lock (_sync)
        {
            _loopEnding = true;
            foreach (var subscription in _subscriptions)
                subscription.Writer.TryComplete();
            _subscriptions.Clear();
        }
    }

    /// <summary>The poll ticks. A tick is a request like any other: it does not
    /// count as file-system activity, so polling cannot feed its own settle window.</summary>
    private async Task PumpAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            _signal.Pulse();
    }

    /// <summary>Waits until the file system has been quiet for the settle
    /// interval. Only directory watcher events count as activity: poll and
    /// refresh requests pass through one window without restarting it.</summary>
    private async Task WaitForQuietAsync(CancellationToken cancellationToken)
    {
        var settleInterval = _options.SettleInterval;
        if (settleInterval <= TimeSpan.Zero)
            return;

        var observed = Volatile.Read(ref _activity);
        while (true)
        {
            await _quietDelay(settleInterval, cancellationToken).ConfigureAwait(false);

            var current = Volatile.Read(ref _activity);
            if (current == observed)
                return;

            observed = current;
        }
    }

    private void OnFileActivity()
    {
        Interlocked.Increment(ref _activity);
        _signal.Pulse();
    }

    private void RecordFailure(Exception exception)
    {
        Volatile.Write(ref _lastError, exception);
        try
        {
            ScanFailed?.Invoke(this, new JvmScanFailedEventArgs(exception));
        }
        catch (Exception)
        {
            // A faulty handler must not end monitoring.
        }
    }

    private static TaskCompletionSource NewFirstScan() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A coalescing wake-up: any number of pulses between reads is one
    /// pending signal.</summary>
    private sealed class AsyncSignal
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        internal void Pulse() => _channel.Writer.TryWrite(0);

        internal async Task WaitAsync(CancellationToken cancellationToken)
        {
            await _channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        internal void Drain()
        {
            while (_channel.Reader.TryRead(out _))
            {
            }
        }
    }
}
