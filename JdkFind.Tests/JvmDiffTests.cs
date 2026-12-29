namespace JdkFind.Tests;

public class JvmDiffTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private sealed class StubJvmProvider(string name, params string[] homes) : IJvmProvider
    {
        public string Name { get; } = name;

        public IEnumerable<string> GetJavaHomes() => homes;
    }

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<IReadOnlyList<Jvm>> LocateAsync(
        bool deduplicate, params IJvmProvider[] providers) =>
        new JdkFinder { Providers = providers, DeduplicateHomes = deduplicate, ProbeRuntimeProperties = false }
            .LocateAsync(Token);

    private static async Task<Jvm> LocateOneAsync(string home) =>
        Assert.Single(await LocateAsync(true, new StubJvmProvider("stub", home)));

    [Fact]
    public async Task Compute_WithoutAPreviousStateReportsEverythingAsAdded()
    {
        var jvm = await LocateOneAsync(TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21"));

        var update = JvmDiff.Compute([], [jvm]);

        Assert.Equal([jvm], update.Snapshot);
        Assert.Equal([jvm], update.Added);
        Assert.Empty(update.Removed);
        Assert.Empty(update.Changed);
    }

    [Fact]
    public async Task Compute_ReportsChangedAndRemovedInstallations()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var removedHome = TestJdk.Create(_temp.FullPath, "17.0.10", "jdk-17");
        var before = await LocateAsync(true, new StubJvmProvider("stub", home, removedHome));

        TestJdk.SetReleaseVersion(home, "25.0.1");
        var after = await LocateAsync(true, new StubJvmProvider("stub", home));

        var update = JvmDiff.Compute(before, after);

        var change = Assert.Single(update.Changed);
        Assert.Equal("21.0.5", change.Previous.Version.Original);
        Assert.Equal("25.0.1", change.Current.Version.Original);
        Assert.Equal(removedHome, Assert.Single(update.Removed).Home.FullName);
        Assert.Empty(update.Added);
        Assert.Same(after[0], Assert.Single(update.Snapshot));
    }

    [Fact]
    public async Task Compute_TreatsAnEqualInstanceAsUnchanged()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var before = await LocateOneAsync(home);
        var after = await LocateOneAsync(home);
        Assert.NotSame(before, after);

        var update = JvmDiff.Compute([before], [after]);

        Assert.Empty(update.Added);
        Assert.Empty(update.Removed);
        Assert.Empty(update.Changed);
    }

    [Fact]
    public async Task Compute_CollapsesDuplicateHomesToTheFirstReported()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var current = await LocateAsync(
            false, new StubJvmProvider("first", home), new StubJvmProvider("second", home));
        Assert.Equal(2, current.Count);

        var update = JvmDiff.Compute([], current);

        Assert.Equal(["first"], Assert.Single(update.Snapshot).Providers);
        Assert.Single(update.Added);
    }

    [Fact]
    public async Task Compute_TreatsAnotherPathToTheSameHomeAsAChange()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links requires privileges on Windows; POSIX only.

        // The monitor identifies installations by physical directory: the same
        // home reached through another path changed, it did not go and come back.
        var real = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");
        var link = Path.Combine(_temp.FullPath, "link-jdk");
        Directory.CreateSymbolicLink(link, real);
        var before = await LocateAsync(true, new StubJvmProvider("stub", link));
        var after = await LocateAsync(true, new StubJvmProvider("stub", real));

        var update = JvmDiff.Compute(before, after);

        var change = Assert.Single(update.Changed);
        Assert.Equal(link, change.Previous.Home.FullName);
        Assert.Equal(real, change.Current.Home.FullName);
        Assert.Empty(update.Added);
        Assert.Empty(update.Removed);
    }
}
