using System.Text.Json.Serialization;
using JdkFind.Json;

namespace JdkFind;

/// <summary>
///     A located JVM installation: a java home directory and what its release
///     file and probed binary say about it. Running a java program needs only
///     the binary — <see cref="Executable" /> — while the installation owns the
///     layout questions (the compiler, other executables via
///     <see cref="Resolve" />).
/// </summary>
public sealed record Jvm
{
    /// <summary>The Java home directory.</summary>
    [JsonConverter(typeof(DirectoryInfoJsonConverter))]
    public required DirectoryInfo Home { get; init; }

    /// <summary>Identifiers of every provider that reported this home, in provider order.</summary>
    public required IReadOnlyList<string> Providers { get; init; }

    /// <summary>The home's own java binary — probed when runtime probing ran.</summary>
    public required JavaExecutable Executable { get; init; }

    /// <summary>The JDK version — a comparable value that also carries the raw
    /// version string: the release file's <c>JAVA_VERSION</c>, falling back to
    /// the probed <c>java.version</c> when the release file omits it.</summary>
    public required JvmVersion Version { get; init; }

    /// <summary>The feature version extracted from <see cref="Version" />; null when it is unparseable.</summary>
    public int? LanguageVersion { get; init; }

    /// <summary>
    ///     Whether this installation's javac accepts language level
    ///     <paramref name="sourceLevel" /> via <c>--release</c> / <c>-source</c> /
    ///     <c>-target</c>. Derived from the major version — javac N supports every
    ///     level up to N, so no separate extraction is needed. Floors below 8
    ///     (dropped across older javac releases) are not modeled; the filter
    ///     horizon is 8+.
    /// </summary>
    public bool SupportsSource(int sourceLevel) => (LanguageVersion ?? 0) >= sourceLevel;

    /// <summary>
    ///     Resolves an executable of this installation by name — <c>java</c>,
    ///     <c>javac</c>, <c>keytool</c>, ... — searching <c>bin</c> and, for the
    ///     JDK 8 inner JRE layout, <c>jre/bin</c>. On Windows the <c>.exe</c>
    ///     suffix may be omitted. Returns null when the installation ships no
    ///     such executable; <paramref name="name" /> must be a bare file name,
    ///     not a path.
    /// </summary>
    public FileInfo? Resolve(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name))
            throw new ArgumentException("The executable name must be a bare file name, not a path.", nameof(name));

        return JavaHomeLayout.FindExecutable(Home.FullName, name) is { } path ? new FileInfo(path) : null;
    }

    /// <summary>
    ///     True when the installation ships a compiler (<c>bin/javac</c>), i.e. it is a
    ///     JDK rather than a runtime-only image (standalone JREs, jlink runtimes).
    /// </summary>
    public bool HasCompiler { get; init; }

    /// <summary>True when <see cref="Version" /> is a pre-release build.</summary>
    public bool Prerelease => Version.IsPreRelease;

    /// <summary>The raw vendor string: the release file's <c>IMPLEMENTOR</c>,
    /// falling back to the probed <c>java.vendor</c>; null when neither reports one.</summary>
    public string? VendorRaw { get; init; }

    /// <summary>The normalized upstream vendor the raw string matched, or <see cref="JvmVendor.Unknown" />.</summary>
    public JvmVendor Vendor { get; init; }

    /// <summary>The distribution per the foojay API naming, or <see cref="JvmDistribution.Unknown" />.</summary>
    public JvmDistribution Distribution { get; init; }

    /// <summary>Compares all value properties; <see cref="JvmVersion" /> compares its canonical parsed value, not the exact original text. Paths use the platform comparer (case-insensitive on Windows/macOS), without resolving symlinks.</summary>
    public bool Equals(Jvm? other) =>
        other is not null &&
        PathComparison.DirectoryEquals(Home, other.Home) &&
        ProviderSequence.Equals(Providers, other.Providers) &&
        EqualityComparer<JavaExecutable>.Default.Equals(Executable, other.Executable) &&
        Version.Equals(other.Version) &&
        LanguageVersion == other.LanguageVersion &&
        HasCompiler == other.HasCompiler &&
        string.Equals(VendorRaw, other.VendorRaw, StringComparison.Ordinal) &&
        Vendor == other.Vendor &&
        Distribution == other.Distribution;

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PathComparison.DirectoryHash(Home));
        ProviderSequence.AddHash(ref hash, Providers);
        hash.Add(Executable);
        hash.Add(Version);
        hash.Add(LanguageVersion);
        hash.Add(HasCompiler);
        hash.Add(VendorRaw);
        hash.Add(Vendor);
        hash.Add(Distribution);
        return hash.ToHashCode();
    }

    /// <summary>Summarizes the installation: language version, full version, distribution and home.</summary>
    public override string ToString() =>
        $"{LanguageVersion?.ToString() ?? "?"} ({Version}) {Distribution} — {Home.FullName}";

    /// <summary>Builds the installation the release file and the probed binary
    /// describe: release values win, and the probed identity fills the values
    /// the release file omits. <paramref name="executable" /> is the
    /// installation's own java binary.</summary>
    internal static Jvm FromRelease(string homePath, JavaExecutable executable, IReadOnlyDictionary<string, string> release)
    {
        var releaseVersion = NonEmpty(release.GetValueOrDefault("JAVA_VERSION"));
        var version = releaseVersion is null ? executable.Version : JvmVersion.Parse(releaseVersion);
        var vendorRaw = NonEmpty(release.GetValueOrDefault("IMPLEMENTOR"))
                        ?? NonEmpty(executable.VendorRaw);
        var implementorVersion = NonEmpty(release.GetValueOrDefault("IMPLEMENTOR_VERSION"))
                                 ?? NonEmpty(executable.VendorVersion);

        return new Jvm
        {
            Home = new DirectoryInfo(homePath),
            Providers = [],
            Executable = executable,
            Version = version,
            LanguageVersion = ReleaseFile.TryGetLanguageVersion(version.Original),
            HasCompiler = File.Exists(Path.Combine(homePath, "bin", JavaHomeLayout.CompilerExecutableName)),
            VendorRaw = vendorRaw,
            Vendor = JvmIdentity.DetectVendor(vendorRaw),
            Distribution = JvmIdentity.DetectDistribution(
                implementorVersion,
                vendorRaw,
                release.ContainsKey("GRAALVM_VERSION")),
        };
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrEmpty(value) ? null : value;
}
