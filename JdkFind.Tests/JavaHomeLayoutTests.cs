namespace JdkFind.Tests;

public class JavaHomeLayoutTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    [Fact]
    public void Probe_AcceptsPlainLayout()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21");

        Assert.Equal(home, JavaHomeLayout.Probe(home));
    }

    [Fact]
    public void Probe_AcceptsMacosBundleLayout()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "bundle.jdk", "Contents", "Home");
        var bundle = Path.Combine(_temp.FullPath, "bundle.jdk");

        Assert.Equal(home, JavaHomeLayout.Probe(bundle));
    }

    [Fact]
    public void Probe_AcceptsHomebrewKegLayout()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec", "openjdk.jdk", "Contents", "Home");
        var keg = Path.Combine(_temp.FullPath, "keg");

        Assert.Equal(home, JavaHomeLayout.Probe(keg));
    }

    [Fact]
    public void Probe_AcceptsHomebrewKegLayout_UnderAnyBundleName()
    {
        // GraalVM's keg bundles the image as graalvm.jdk, not openjdk.jdk.
        var home = TestJdk.Create(_temp.FullPath, "25.0.4.1.1", "keg", "libexec", "graalvm.jdk", "Contents", "Home");
        var keg = Path.Combine(_temp.FullPath, "keg");

        Assert.Equal(home, JavaHomeLayout.Probe(keg));
    }

    [Fact]
    public void Probe_AcceptsLinuxHomebrewKegLayout()
    {
        // Linux formulae install the image straight into libexec.
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec");

        Assert.Equal(home, JavaHomeLayout.Probe(Path.Combine(_temp.FullPath, "keg")));
    }

    [Fact]
    public void Probe_KegWithSeveralKnownBundles_PicksDeterministically()
    {
        // Real kegs hold a single bundle; if one ever holds both known names, the
        // pick must come from the fixed probe order, not filesystem enumeration.
        var openjdk = TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec", "openjdk.jdk", "Contents", "Home");
        TestJdk.Create(_temp.FullPath, "25.0.4.1.1", "keg", "libexec", "graalvm.jdk", "Contents", "Home");
        var keg = Path.Combine(_temp.FullPath, "keg");

        Assert.Equal(openjdk, JavaHomeLayout.Probe(keg));
        Assert.Equal(openjdk, JavaHomeLayout.Probe(keg));
    }

    [Fact]
    public void Probe_KegBundleUnderAnUnknownName_IsNotRecognized()
    {
        // The keg bundle names are a fixed list, so probing does not enumerate
        // libexec. A JDK bundled under some other name — a third-party tap's
        // formula — is out of scope by design.
        TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec", "unlisted.jdk", "Contents", "Home");
        var keg = Path.Combine(_temp.FullPath, "keg");

        Assert.Null(JavaHomeLayout.Probe(keg));
    }

    [Fact]
    public void GetInstallationRoot_StripsTheBundleAndKegSuffixes()
    {
        // Siblings of an installation land in the parent of its root, so the root
        // must be the thing that was installed, not the home nested inside it.
        Assert.Equal(
            Path.Combine(_temp.FullPath, "jdk-21"),
            JavaHomeLayout.GetInstallationRoot(TestJdk.Create(_temp.FullPath, "21.0.5", "jdk-21")));
        Assert.Equal(
            Path.Combine(_temp.FullPath, "bundle.jdk"),
            JavaHomeLayout.GetInstallationRoot(TestJdk.Create(_temp.FullPath, "21.0.5", "bundle.jdk", "Contents", "Home")));
        Assert.Equal(
            Path.Combine(_temp.FullPath, "keg"),
            JavaHomeLayout.GetInstallationRoot(
                TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec", "openjdk.jdk", "Contents", "Home")));
        Assert.Equal(
            Path.Combine(_temp.FullPath, "keg"),
            JavaHomeLayout.GetInstallationRoot(TestJdk.Create(_temp.FullPath, "21.0.5", "keg", "libexec")));
    }

    [Fact]
    public void GetWatchDirectories_WatchesTheInstallationDirectoryAndTheHomeTopLevel()
    {
        var home = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk-21");
        Assert.Equal([Path.Combine(_temp.FullPath, "jdks"), home], JavaHomeLayout.GetWatchDirectories(home));

        // A bundle's home sits two levels down; its siblings land next to the bundle.
        var bundleHome = TestJdk.Create(_temp.FullPath, "21.0.5", "bundle.jdk", "Contents", "Home");
        Assert.Equal([_temp.FullPath, bundleHome], JavaHomeLayout.GetWatchDirectories(bundleHome));
    }

    [Fact]
    public void Probe_RejectsIncompleteHomes()
    {
        var root = _temp.FullPath;

        var javaOnly = Path.Combine(root, "java-only");
        Directory.CreateDirectory(Path.Combine(javaOnly, "bin"));
        File.WriteAllText(Path.Combine(javaOnly, "bin", JavaHomeLayout.JavaExecutableName), string.Empty);

        var releaseOnly = Path.Combine(root, "release-only");
        Directory.CreateDirectory(releaseOnly);
        File.WriteAllText(Path.Combine(releaseOnly, "release"), "JAVA_VERSION=\"21\"");

        var empty = Path.Combine(root, "empty");
        Directory.CreateDirectory(empty);

        Assert.Null(JavaHomeLayout.Probe(javaOnly));
        Assert.Null(JavaHomeLayout.Probe(releaseOnly));
        Assert.Null(JavaHomeLayout.Probe(empty));
        Assert.Null(JavaHomeLayout.Probe(Path.Combine(root, "missing")));
        Assert.Null(JavaHomeLayout.Probe(string.Empty));
    }

    public void Dispose() => _temp.Dispose();
}
