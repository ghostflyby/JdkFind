namespace JdkFind.Tests;

public class JvmProbeCacheTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private sealed class StubJvmProvider(string name, params string[] homes) : IJvmProvider
    {
        public string Name { get; } = name;

        public IEnumerable<string> GetJavaHomes() => homes;
    }

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The unprobed installations of one directory walk, as the monitor's scan produces them.</summary>
    private static Task<IReadOnlyList<Jvm>> ScanAsync(params IJvmProvider[] providers) =>
        new JdkFinder { Providers = providers, ProbeRuntimeProperties = false }.LocateAsync(Token);

    private static JdkFinder Finder(bool probeRuntime) => new() { ProbeRuntimeProperties = probeRuntime };

    [Fact]
    public async Task ResolveAsync_ProbesAnInstallationOnceUntilItChanges()
    {
        if (OperatingSystem.IsWindows())
            return; // The counting probe is a POSIX script.

        var home = TestJdk.CreateCountingProbe(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        var finder = Finder(probeRuntime: true);

        var first = await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token);
        var unchanged = await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token);

        Assert.Equal("ScriptedRuntime", Assert.Single(first).Executable.RuntimeName);
        Assert.Same(first[0], unchanged[0]);
        Assert.Equal(1, TestJdk.ProbeCount(home));

        TestJdk.SetReleaseVersion(home, "22.0.1");
        var changed = await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token);

        Assert.NotSame(first[0], changed[0]);
        Assert.Equal("22.0.1", changed[0].Version.Original);
        Assert.Equal(2, TestJdk.ProbeCount(home));
    }

    [Fact]
    public async Task ResolveAsync_ReprobesAFailedProbeUntilItSucceeds()
    {
        if (OperatingSystem.IsWindows())
            return; // The counting probe is a POSIX script.

        // The fixture's bin/java is an empty file: starting it fails.
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        var finder = Finder(probeRuntime: true);

        var failed = (await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token))[0];
        Assert.NotNull(failed.Executable.StartFailure);

        // A failed installation is probed again on every pass ...
        var retried = (await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token))[0];
        Assert.NotSame(failed, retried);
        Assert.NotNull(retried.Executable.StartFailure);

        // ... until it works, after which it is left alone.
        TestJdk.InstallCountingProbe(home, "21.0.5");
        var repaired = (await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token))[0];
        var stable = (await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token))[0];
        Assert.Null(repaired.Executable.StartFailure);
        Assert.Same(repaired, stable);
        Assert.Equal(1, TestJdk.ProbeCount(home));
    }

    [Fact]
    public async Task ResolveAsync_AProviderChangeAloneKeepsTheProbe()
    {
        if (OperatingSystem.IsWindows())
            return; // The counting probe is a POSIX script.

        var home = TestJdk.CreateCountingProbe(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        var finder = Finder(probeRuntime: true);

        var first = await cache.ResolveAsync(
            await ScanAsync(new StubJvmProvider("a", home)), finder, Token);
        var second = await cache.ResolveAsync(
            await ScanAsync(new StubJvmProvider("a", home), new StubJvmProvider("b", home)), finder, Token);

        // The probe never depends on the providers, but the published instance
        // lists those that report the home now, which is a change for consumers.
        var jvm = Assert.Single(second);
        Assert.Equal(["a", "b"], jvm.Providers);
        Assert.Equal("ScriptedRuntime", jvm.Executable.RuntimeName);
        Assert.Equal(1, TestJdk.ProbeCount(home));
        Assert.Single(JvmDiff.Compute(first, second).Changed);
    }

    [Fact]
    public async Task ResolveAsync_DropsTheCacheWhenTheProbeModeChanges()
    {
        if (OperatingSystem.IsWindows())
            return; // The counting probe is a POSIX script.

        var home = TestJdk.CreateCountingProbe(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        var stub = new StubJvmProvider("stub", home);

        var probed = await cache.ResolveAsync(await ScanAsync(stub), Finder(probeRuntime: true), Token);
        var unprobed = await cache.ResolveAsync(await ScanAsync(stub), Finder(probeRuntime: false), Token);
        var probedAgain = await cache.ResolveAsync(await ScanAsync(stub), Finder(probeRuntime: true), Token);

        Assert.Equal("ScriptedRuntime", probed[0].Executable.RuntimeName);
        Assert.Null(unprobed[0].Executable.RuntimeName);
        Assert.Equal("ScriptedRuntime", probedAgain[0].Executable.RuntimeName);
        Assert.Equal(2, TestJdk.ProbeCount(home));
    }

    [Fact]
    public async Task ResolveAsync_ProbesPendingInstallationsConcurrently()
    {
        if (OperatingSystem.IsWindows())
            return; // The rendezvous probes are POSIX shell scripts.

        // Each probe waits for the other's marker before finishing and records
        // whether it saw it. Serialized probes leave only the second marker; no
        // wall-clock threshold can be flaky on a loaded runner.
        var rendezvous = Path.Combine(_temp.FullPath, "rendezvous");
        Directory.CreateDirectory(rendezvous);
        var first = TestJdk.CreateRendezvousProbe(_temp.FullPath, "21.0.5", rendezvous,
            "first", "second", "jdks", "first");
        var second = TestJdk.CreateRendezvousProbe(_temp.FullPath, "17.0.2", rendezvous,
            "second", "first", "jdks", "second");

        var resolved = await new JvmProbeCache().ResolveAsync(
            await ScanAsync(new StubJvmProvider("stub", first, second)), Finder(probeRuntime: true), Token);

        Assert.Equal(2, resolved.Count);
        Assert.True(File.Exists(Path.Combine(rendezvous, "first.overlap")),
            "the first probe never observed the second probe");
        Assert.True(File.Exists(Path.Combine(rendezvous, "second.overlap")),
            "the second probe never observed the first probe");
    }

    [Fact]
    public async Task ResolveAsync_WithoutProbingKeepsTheScannedInstances()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        var finder = Finder(probeRuntime: false);

        var scanned = await ScanAsync(new StubJvmProvider("stub", home));
        var first = await cache.ResolveAsync(scanned, finder, Token);
        var second = await cache.ResolveAsync(await ScanAsync(new StubJvmProvider("stub", home)), finder, Token);

        Assert.Same(scanned[0], first[0]);
        Assert.Same(first[0], second[0]);
    }

    [Fact]
    public async Task ResolveAsync_CollapsesDuplicateHomesToTheFirstReported()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var cache = new JvmProbeCache();
        // The finder was asked not to deduplicate; the monitor still keys by physical home.
        var duplicates = new JdkFinder
        {
            Providers = [new StubJvmProvider("first", home), new StubJvmProvider("second", home)],
            DeduplicateHomes = false,
            ProbeRuntimeProperties = false,
        };

        var resolved = await cache.ResolveAsync(await duplicates.LocateAsync(Token), Finder(probeRuntime: false), Token);

        Assert.Equal(["first"], Assert.Single(resolved).Providers);
    }
}
