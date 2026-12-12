using System.Runtime.Versioning;

namespace JdkFind.Tests;

/// <summary>
///     Pins the release-file/probe fallback of the installation identity: the
///     release file stays authoritative, and the binary's probe fills only the
///     values the release file omits. Windows is skipped — the fake java
///     executable is a POSIX shell script.
/// </summary>
public class JvmIdentityFallbackTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private sealed class StubJvmProvider(string name, params string[] homes) : IJvmProvider
    {
        public string Name { get; } = name;

        public IEnumerable<string> GetJavaHomes() => homes;
    }

    [Fact]
    public void Locate_FillsMissingReleaseIdentityFromProbe()
    {
        if (OperatingSystem.IsWindows())
            return;

        var home = CreateHome(
            "probe-identity",
            """
            OS_ARCH="amd64"
            JAVA_RUNTIME_NAME="OpenJDK Runtime Environment"
            """,
            """
            java.version = 25.0.4-internal
            java.vendor = Eclipse Adoptium
            java.vendor.version = Temurin-25.0.4+1
            os.arch = amd64
            """);
        var finder = new JdkFinder { Providers = [new StubJvmProvider("stub", home)] };

        var jvm = Assert.Single(finder.Locate());

        Assert.Equal("25.0.4-internal", jvm.Version.Original);
        Assert.Equal(25, jvm.Version.Core.Major);
        Assert.Equal(25, jvm.LanguageVersion);
        Assert.Equal("Eclipse Adoptium", jvm.VendorRaw);
        Assert.Equal(JvmVendor.Adoptium, jvm.Vendor);
        Assert.Equal(JvmDistribution.Temurin, jvm.Distribution);
        Assert.Equal("Temurin-25.0.4+1", jvm.Executable.VendorVersion);
        Assert.Equal("25.0.4-internal", jvm.Executable.Version.Original);
    }

    [Fact]
    public void Locate_ReleaseIdentityWinsOverProbe()
    {
        if (OperatingSystem.IsWindows())
            return;

        var home = CreateHome(
            "release-identity",
            """
            JAVA_VERSION="21.0.5"
            IMPLEMENTOR="Eclipse Adoptium"
            IMPLEMENTOR_VERSION="Temurin-21.0.5+11"
            """,
            """
            java.version = 17.0.9
            java.vendor = Probe Vendor
            java.vendor.version = Probe-17.0.9
            """);
        var finder = new JdkFinder { Providers = [new StubJvmProvider("stub", home)] };

        var jvm = Assert.Single(finder.Locate());

        Assert.Equal("21.0.5", jvm.Version.Original);
        Assert.Equal(JvmVendor.Adoptium, jvm.Vendor);
        Assert.Equal(JvmDistribution.Temurin, jvm.Distribution);

        Assert.Equal("17.0.9", jvm.Executable.Version.Original);
        Assert.Equal("Probe Vendor", jvm.Executable.VendorRaw);
        Assert.Equal("Probe-17.0.9", jvm.Executable.VendorVersion);
    }

    [Fact]
    public void Locate_WithoutProbe_LeavesMissingIdentityEmpty()
    {
        if (OperatingSystem.IsWindows())
            return;

        var home = CreateHome("unprobed", "OS_ARCH=\"amd64\"", "java.version = 25.0.4-internal");
        var finder = new JdkFinder
        {
            Providers = [new StubJvmProvider("stub", home)],
            ProbeRuntimeProperties = false,
        };

        var jvm = Assert.Single(finder.Locate());

        Assert.Equal(string.Empty, jvm.Version.Original);
        Assert.Null(jvm.LanguageVersion);
        Assert.Null(jvm.VendorRaw);
        Assert.Equal(JvmVendor.Unknown, jvm.Vendor);
        Assert.Equal(JvmDistribution.Unknown, jvm.Distribution);
    }

    [Fact]
    public void Locate_EmptyReleaseIdentityFallsBackToProbe()
    {
        if (OperatingSystem.IsWindows())
            return;

        var home = CreateHome(
            "empty-identity",
            """
            JAVA_VERSION=""
            IMPLEMENTOR=""
            IMPLEMENTOR_VERSION=""
            """,
            """
            java.version = 25.0.4-internal
            java.vendor = Eclipse Adoptium
            java.vendor.version = Temurin-25.0.4+1
            """);
        var finder = new JdkFinder { Providers = [new StubJvmProvider("stub", home)] };

        var jvm = Assert.Single(finder.Locate());

        Assert.Equal("25.0.4-internal", jvm.Version.Original);
        Assert.Equal(25, jvm.LanguageVersion);
        Assert.Equal("Eclipse Adoptium", jvm.VendorRaw);
        Assert.Equal(JvmVendor.Adoptium, jvm.Vendor);
        Assert.Equal(JvmDistribution.Temurin, jvm.Distribution);
    }

    [Fact]
    public void Locate_WhitespaceOnlyReleaseVersion_IsTreatedAsPresentText()
    {
        if (OperatingSystem.IsWindows())
            return;

        // The fallback keeps a present-but-unparseable JAVA_VERSION verbatim:
        // only a missing or empty value yields to the probe. A whitespace-only
        // value is still present text, so it stays as the raw version and the
        // table renders it blank.
        var home = CreateHome(
            "whitespace-version",
            "JAVA_VERSION=\"   \"",
            "java.version = 25.0.4-internal");
        var finder = new JdkFinder { Providers = [new StubJvmProvider("stub", home)] };

        var jvm = Assert.Single(finder.Locate());

        Assert.Equal("   ", jvm.Version.Original);
        Assert.Null(jvm.LanguageVersion);
        Assert.Equal("25.0.4-internal", jvm.Executable.Version.Original);
    }

    [Fact]
    public void FromExecutable_InstallationFillsMissingReleaseVersion()
    {
        if (OperatingSystem.IsWindows())
            return;

        var home = CreateHome("installation", "OS_ARCH=\"amd64\"", "java.version = 25.0.4-internal");
        var executable = new JdkFinder().FromExecutable(
            Path.Combine(home, "bin", JavaHomeLayout.JavaExecutableName));

        Assert.NotNull(executable);
        var installation = executable.Installation;
        Assert.NotNull(installation);
        Assert.Equal("25.0.4-internal", installation.Version.Original);
        Assert.Equal(25, installation.LanguageVersion);
    }

    /// <summary>Creates a home with a release file and a fake java executable
    /// that prints the given system properties. POSIX only.</summary>
    [UnsupportedOSPlatform("windows")]
    private string CreateHome(string name, string release, string probe)
    {
        var home = Path.Combine(_temp.FullPath, name);
        Directory.CreateDirectory(Path.Combine(home, "bin"));
        var java = Path.Combine(home, "bin", JavaHomeLayout.JavaExecutableName);
        File.WriteAllText(java, "#!/bin/sh\ncat >&2 <<'EOPROBE'\n" + probe + "\nEOPROBE\n");
        File.SetUnixFileMode(java, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(home, "release"), release);
        return home;
    }

    public void Dispose() => _temp.Dispose();
}
