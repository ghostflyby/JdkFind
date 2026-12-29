using System.Threading.Channels;

namespace JdkFind.Tests;

public class JvmMonitorTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed class StubProvider(string name, IReadOnlyList<string> homes) : IJvmProvider
    {
        public string Name { get; } = name;

        public IEnumerable<string> GetJavaHomes() => homes;
    }

    /// <summary>Counts its scans, so tests assert how many ran.</summary>
    private sealed class CountingProvider(IReadOnlyList<string> homes) : IJvmProvider
    {
        private int _calls;

        public string Name => "counting";

        public int Calls => Volatile.Read(ref _calls);

        public IEnumerable<string> GetJavaHomes()
        {
            Interlocked.Increment(ref _calls);
            return homes;
        }
    }

    /// <summary>Counts its scans and signals each one as it starts, so tests can
    /// order steps on the monitor's progress rather than on delays.</summary>
    private sealed class SignallingProvider : IJvmProvider
    {
        private readonly Channel<byte> _scans = Channel.CreateUnbounded<byte>();
        private int _scansStarted;

        public string Name => "signalling";

        internal List<string> Candidates { get; set; } = [];

        internal int Scans => Volatile.Read(ref _scansStarted);

        public IEnumerable<string> GetJavaHomes()
        {
            Interlocked.Increment(ref _scansStarted);
            _scans.Writer.TryWrite(0);
            return Candidates;
        }

        /// <summary>Completes once a scan that has not been observed yet started.</summary>
        internal async Task NextScanAsync(CancellationToken cancellationToken) =>
            await _scans.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Fails its first scan, then reports normally.</summary>
    private sealed class FlakyProvider(IReadOnlyList<string> homes) : IJvmProvider
    {
        private int _calls;

        public string Name => "flaky";

        public IEnumerable<string> GetJavaHomes() =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("boom") : homes;
    }

    /// <summary>Hands the test every settle window the monitor opens; a window
    /// closes only when the test releases it.</summary>
    private sealed class DelayGate
    {
        private readonly Channel<TaskCompletionSource> _delays =
            Channel.CreateUnbounded<TaskCompletionSource>();

        internal Task Delay(TimeSpan interval, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _delays.Writer.TryWrite(completion);
            return completion.Task.WaitAsync(cancellationToken);
        }

        internal async Task<TaskCompletionSource> NextWindowAsync(CancellationToken cancellationToken) =>
            await _delays.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Stands in for the file-system watchers: records what the monitor
    /// wants watched and lets the test raise a change.</summary>
    private sealed class FakeDirectoryWatcher(Action onChange) : IDirectoryWatcher
    {
        private readonly List<string> _directories = [];

        internal IReadOnlyList<string> Directories => _directories;

        public void Watch(IReadOnlyList<string> directories)
        {
            _directories.Clear();
            _directories.AddRange(directories);
        }

        internal void RaiseChange() => onChange();

        public void Dispose()
        {
        }
    }

    /// <summary>Creates the fake watcher when the monitor starts and hands it
    /// to the test afterwards.</summary>
    private sealed class WatcherFactory
    {
        private FakeDirectoryWatcher? _watcher;

        internal FakeDirectoryWatcher Watcher =>
            _watcher ?? throw new InvalidOperationException("The monitor has not started.");

        internal IDirectoryWatcher Create(Action onChange) => _watcher = new FakeDirectoryWatcher(onChange);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JdkFinder FinderFor(IJvmProvider provider, bool probeRuntime = false) =>
        new() { Providers = [provider], ProbeRuntimeProperties = probeRuntime };

    /// <summary>A monitor that never polls, settles instantly and watches nothing.</summary>
    private static JvmMonitor CreateMonitor(IJvmProvider provider, bool probeRuntime = false) =>
        new(FinderFor(provider, probeRuntime), new JvmMonitorOptions
        {
            PollInterval = TimeSpan.Zero,
            WatchFileSystem = false,
            SettleInterval = TimeSpan.Zero,
        });

    /// <summary>A monitor that never polls, with the settle window under the
    /// gate's control and the file-system watchers faked.</summary>
    private static JvmMonitor CreateGatedMonitor(
        IJvmProvider provider, DelayGate gate, WatcherFactory factory, TimeSpan? settleInterval = null) =>
        new(FinderFor(provider), new JvmMonitorOptions
        {
            PollInterval = TimeSpan.Zero,
            SettleInterval = settleInterval ?? TimeSpan.FromMilliseconds(1),
        }, gate.Delay, factory.Create);

    private static async Task<JvmUpdate> NextAsync(
        IAsyncEnumerator<JvmUpdate> enumerator, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(timeout.Token));
        return enumerator.Current;
    }

    private static List<string> Homes(IEnumerable<Jvm> jvms) => [.. jvms.Select(jvm => jvm.Home.FullName)];

    [Fact]
    public async Task WatchAsync_EmitsTheCurrentStateThenDeltas()
    {
        var first = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var second = TestJdk.Create(_temp.FullPath, "17.0.10", "jdk-17");
        var homes = new List<string> { first, second };
        var monitor = CreateMonitor(new StubProvider("stub", homes));
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);

        var initial = await NextAsync(enumerator, Token);
        Assert.Equal([first, second], Homes(initial.Snapshot));
        Assert.Equal(2, initial.Added.Count);
        Assert.Empty(initial.Removed);
        Assert.Empty(initial.Changed);

        var third = TestJdk.Create(_temp.FullPath, "23.0.1", "jdk-23");
        homes.Add(third);
        monitor.RequestRefresh();

        var addition = await NextAsync(enumerator, Token);
        Assert.Equal([third], Homes(addition.Added));
        Assert.Equal(3, addition.Snapshot.Count);
        Assert.Empty(addition.Removed);
        Assert.Empty(addition.Changed);

        // Rewriting the release file keeps the home but changes its metadata.
        TestJdk.SetReleaseVersion(first, "25.0.1");
        monitor.RequestRefresh();

        var mutation = await NextAsync(enumerator, Token);
        var change = Assert.Single(mutation.Changed);
        Assert.Equal(first, change.Previous.Home.FullName);
        Assert.Equal(first, change.Current.Home.FullName);
        Assert.Equal("21.0.5", change.Previous.Version.Original);
        Assert.Equal("25.0.1", change.Current.Version.Original);
        Assert.Empty(mutation.Added);
        Assert.Empty(mutation.Removed);

        homes.Remove(second);
        monitor.RequestRefresh();

        var removal = await NextAsync(enumerator, Token);
        Assert.Equal([second], Homes(removal.Removed));
        Assert.Empty(removal.Added);
        Assert.Empty(removal.Changed);
        Assert.Equal(2, removal.Snapshot.Count);
    }

    [Fact]
    public async Task WatchAsync_ServesEverySubscriberFromTheCurrentState()
    {
        var first = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var homes = new List<string> { first };
        var monitor = CreateMonitor(new StubProvider("stub", homes));

        await using var early = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(early, Token);

        // A late subscriber starts from the current state rather than waiting
        // for the next scan.
        await using var late = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        Assert.Equal([first], Homes((await NextAsync(late, Token)).Added));

        // Both see the next change relative to what they received.
        var second = TestJdk.Create(_temp.FullPath, "25.0.1", "jdk-25");
        homes.Add(second);
        monitor.RequestRefresh();
        Assert.Equal([second], Homes((await NextAsync(early, Token)).Added));
        Assert.Equal([second], Homes((await NextAsync(late, Token)).Added));
    }

    [Fact]
    public async Task WatchAsync_ConflatesScansForASubscriberThatFallsBehind()
    {
        var first = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var homes = new List<string> { first };
        var provider = new SignallingProvider { Candidates = homes };
        var gate = new DelayGate();
        var monitor = CreateGatedMonitor(provider, gate, new WatcherFactory());
        await monitor.StartAsync(Token);
        await provider.NextScanAsync(Token);

        await using var slow = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(slow, Token);

        // Scans publish while the subscriber is not pulling. The loop opens the
        // next window only after the previous scan published, and the provider
        // signals once a scan has started — past the point where pending requests
        // are consumed — which orders the steps without delays.
        var second = TestJdk.Create(_temp.FullPath, "25.0.1", "jdk-25");
        homes.Add(second);
        monitor.RequestRefresh();
        (await gate.NextWindowAsync(Token)).SetResult();
        await provider.NextScanAsync(Token);

        var third = TestJdk.Create(_temp.FullPath, "23.0.1", "jdk-23");
        homes.Add(third);
        monitor.RequestRefresh();
        (await gate.NextWindowAsync(Token)).SetResult();
        await provider.NextScanAsync(Token);

        // One more scan behind the third marks it as published; it changes nothing.
        monitor.RequestRefresh();
        (await gate.NextWindowAsync(Token)).SetResult();
        await provider.NextScanAsync(Token);

        var update = await NextAsync(slow, Token);
        Assert.Equal([first, second, third], Homes(update.Snapshot));
        Assert.Equal([second, third], Homes(update.Added));
        Assert.Equal(4, provider.Scans);
    }

    [Fact]
    public async Task UpdateFinder_DiffsAgainstThePreviousSnapshot()
    {
        var old = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-old");
        var replacement = TestJdk.Create(_temp.FullPath, "25.0.1", "jdk-new");
        var monitor = CreateMonitor(new StubProvider("first", [old]));
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);

        monitor.UpdateFinder(FinderFor(new StubProvider("second", [replacement])));

        var update = await NextAsync(enumerator, Token);
        Assert.Equal(replacement, Assert.Single(update.Added).Home.FullName);
        Assert.Equal(old, Assert.Single(update.Removed).Home.FullName);
        Assert.Empty(update.Changed);
        Assert.Single(update.Snapshot);
    }

    [Fact]
    public async Task WatchAsync_PollsOnTheConfiguredInterval()
    {
        var first = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var homes = new List<string> { first };
        var monitor = new JvmMonitor(FinderFor(new StubProvider("stub", homes)), new JvmMonitorOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            WatchFileSystem = false,
            // A poll passes through the settle window without restarting it, so
            // a window longer than the poll must not starve the scan.
            SettleInterval = TimeSpan.FromMilliseconds(100),
        });
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);

        var second = TestJdk.Create(_temp.FullPath, "25.0.1", "jdk-25");
        homes.Add(second);

        var update = await NextAsync(enumerator, Token);
        Assert.Equal(second, Assert.Single(update.Added).Home.FullName);
        Assert.Equal(2, update.Snapshot.Count);
    }

    [Fact]
    public async Task StartAsync_CompletesOnceTheInitialScanHasRun()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = CreateMonitor(new StubProvider("stub", [home]));

        await monitor.StartAsync(Token);

        Assert.Equal([home], Homes(monitor.Current));
        Assert.Null(monitor.LastError);
    }

    [Fact]
    public async Task WatchAsync_WaitsForTheFileSystemToSettleAndRestartsTheWindowOnActivity()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var provider = new CountingProvider([home]);
        var gate = new DelayGate();
        var factory = new WatcherFactory();
        var monitor = CreateGatedMonitor(provider, gate, factory);
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);
        Assert.Equal(1, provider.Calls);

        var next = enumerator.MoveNextAsync().AsTask();
        factory.Watcher.RaiseChange();
        var first = await gate.NextWindowAsync(Token);

        // Activity while the window is open restarts it instead of scanning at once.
        factory.Watcher.RaiseChange();
        first.SetResult();
        var second = await gate.NextWindowAsync(Token);
        Assert.False(next.IsCompleted);
        Assert.Equal(1, provider.Calls);

        second.SetResult();
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(2, provider.Calls);

        // A refresh request is not file-system activity: it passes through one window.
        next = enumerator.MoveNextAsync().AsTask();
        monitor.RequestRefresh();
        (await gate.NextWindowAsync(Token)).SetResult();
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task RequestRefresh_CollapsesIntoOneScan()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var provider = new CountingProvider([home]);
        var gate = new DelayGate();
        var monitor = CreateGatedMonitor(provider, gate, new WatcherFactory());
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);

        var next = enumerator.MoveNextAsync().AsTask();
        monitor.RequestRefresh();
        monitor.RequestRefresh();
        monitor.RequestRefresh();
        (await gate.NextWindowAsync(Token)).SetResult();

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task WatchAsync_WatchesTheDirectoriesInstallationsLiveIn()
    {
        var jdks = Path.Combine(_temp.FullPath, "jdks");
        var home = TestJdk.Create(jdks, "21.0.5", "jdk-21");
        var homes = new List<string> { home };
        var factory = new WatcherFactory();
        var monitor = CreateGatedMonitor(
            new StubProvider("stub", homes), new DelayGate(), factory, TimeSpan.Zero);
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);

        // The directory installations are placed in, and the home's own top level.
        Assert.Equal([jdks, home], factory.Watcher.Directories);

        // A file-system event alone schedules a scan, which finds a new sibling.
        var second = TestJdk.Create(jdks, "25.0.1", "jdk-25");
        homes.Add(second);
        factory.Watcher.RaiseChange();

        var update = await NextAsync(enumerator, Token);
        Assert.Equal(second, Assert.Single(update.Added).Home.FullName);
        Assert.Equal([jdks, home, second], factory.Watcher.Directories);
    }

    [Fact]
    public async Task WatchAsync_WatchesNothingWhenWatchingIsDisabled()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = new JvmMonitor(FinderFor(new StubProvider("stub", [home])), new JvmMonitorOptions
        {
            PollInterval = TimeSpan.Zero,
            WatchFileSystem = false,
            SettleInterval = TimeSpan.Zero,
        }, static (_, _) => Task.CompletedTask,
            static _ => throw new InvalidOperationException("The watcher must not be created."));
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);

        Assert.Single((await NextAsync(enumerator, Token)).Snapshot);
        monitor.RequestRefresh();
        Assert.Single((await NextAsync(enumerator, Token)).Snapshot);
    }

    [Fact]
    public async Task WatchAsync_NoticesInstallsAndRemovalsThroughTheFileSystem()
    {
        var jdks = Path.Combine(_temp.FullPath, "jdks");
        var home = TestJdk.Create(jdks, "21.0.5", "jdk-21");
        var homes = new List<string> { home };
        var monitor = new JvmMonitor(FinderFor(new StubProvider("stub", homes)), new JvmMonitorOptions
        {
            PollInterval = TimeSpan.Zero,
            SettleInterval = TimeSpan.FromMilliseconds(100),
        });
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(enumerator, Token);

        // No refresh request: the watcher on the parent directory reports the change.
        var second = TestJdk.Create(jdks, "25.0.1", "jdk-25");
        homes.Add(second);
        Assert.Equal(second, Assert.Single((await NextAsync(enumerator, Token)).Added).Home.FullName);

        homes.Remove(home);
        Directory.Delete(home, true);
        Assert.Equal(home, Assert.Single((await NextAsync(enumerator, Token)).Removed).Home.FullName);
    }

    [Fact]
    public async Task Scan_ProbesAnInstallationOnlyUntilItChanges()
    {
        if (OperatingSystem.IsWindows())
            return; // The counting probe is a POSIX script.

        var home = TestJdk.CreateCountingProbe(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = CreateMonitor(new StubProvider("stub", [home]), probeRuntime: true);
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);

        var initial = await NextAsync(enumerator, Token);
        Assert.Equal("ScriptedRuntime", Assert.Single(initial.Snapshot).Executable.RuntimeName);

        // An unchanged installation is not probed again and keeps its instance.
        monitor.RequestRefresh();
        var unchanged = await NextAsync(enumerator, Token);
        Assert.Same(initial.Snapshot[0], unchanged.Snapshot[0]);
        Assert.Equal(1, TestJdk.ProbeCount(home));

        // A rewritten release file is a change, and the installation is probed for it.
        TestJdk.SetReleaseVersion(home, "22.0.1");
        monitor.RequestRefresh();
        var change = Assert.Single((await NextAsync(enumerator, Token)).Changed);
        Assert.Equal("22.0.1", change.Current.Version.Original);
        Assert.Equal("ScriptedRuntime", change.Current.Executable.RuntimeName);
        Assert.Equal(2, TestJdk.ProbeCount(home));
    }

    [Fact]
    public async Task ScanFailure_IsReportedAndMonitoringContinues()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = CreateMonitor(new FlakyProvider([home]));
        var failures = new List<Exception>();
        monitor.ScanFailed += (_, e) => failures.Add(e.Exception);
        monitor.ScanFailed += (_, _) => throw new InvalidOperationException("a faulty handler");

        // The initial scan failed; starting still completes and the failure is on record.
        await monitor.StartAsync(Token);
        var failure = Assert.Single(failures);
        Assert.Equal("boom", failure.Message);
        Assert.Same(failure, monitor.LastError);
        Assert.Empty(monitor.Current);

        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        monitor.RequestRefresh();

        // The recovered scan reaches the stream and clears the error.
        var update = await NextAsync(enumerator, Token);
        Assert.Equal(home, Assert.Single(update.Added).Home.FullName);
        Assert.Null(monitor.LastError);
    }

    [Fact]
    public async Task WatchAsync_CancellationEndsTheStream()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = CreateMonitor(new StubProvider("stub", [home]));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        // The linked token is the subject of this test, not the test runner's token.
#pragma warning disable xUnit1051
        await using var enumerator = monitor.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
#pragma warning restore xUnit1051
        _ = await NextAsync(enumerator, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => enumerator.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task DisposeAsync_EndsEveryStreamGracefully()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var monitor = CreateMonitor(new StubProvider("stub", [home]));
        await using var first = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        await using var second = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        _ = await NextAsync(first, Token);
        _ = await NextAsync(second, Token);

        await monitor.DisposeAsync();

        Assert.False(await first.MoveNextAsync());
        Assert.False(await second.MoveNextAsync());
        Assert.Equal([home], Homes(monitor.Current));
        await using var late = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => late.MoveNextAsync().AsTask());

        // Idempotent.
        await monitor.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_BeforeTheMonitorStarted_IsHarmless()
    {
        var monitor = new JvmMonitor(FinderFor(new StubProvider("stub", [])));

        await monitor.DisposeAsync();
        await monitor.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => monitor.StartAsync(Token));
    }

    [Fact]
    public async Task WatchAsync_CollapsesDuplicatePhysicalHomes()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var finder = new JdkFinder
        {
            Providers = [new StubProvider("first", [home]), new StubProvider("second", [home])],
            DeduplicateHomes = false,
            ProbeRuntimeProperties = false,
        };
        var monitor = new JvmMonitor(finder, new JvmMonitorOptions
        {
            PollInterval = TimeSpan.Zero,
            WatchFileSystem = false,
            SettleInterval = TimeSpan.Zero,
        });
        await using var enumerator = monitor.WatchAsync(Token).GetAsyncEnumerator(Token);
        var initial = await NextAsync(enumerator, Token);

        var jvm = Assert.Single(initial.Snapshot);
        Assert.Equal(["first"], jvm.Providers);
        Assert.Single(initial.Added);
        Assert.Empty(initial.Removed);
    }

    [Fact]
    public void Constructor_RejectsIntervalsBeyondTheSystemTimer()
    {
        var finder = FinderFor(new StubProvider("stub", []));

        Assert.Throws<ArgumentOutOfRangeException>(() => new JvmMonitor(
            finder, new JvmMonitorOptions { PollInterval = TimeSpan.MaxValue }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JvmMonitor(
            finder, new JvmMonitorOptions { SettleInterval = TimeSpan.MaxValue }));
    }
}
