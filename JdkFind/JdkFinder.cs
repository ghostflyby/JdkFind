using System.Security;
using JdkFind.Providers;

namespace JdkFind;

/// <summary>
///     A configured JVM finder. Instances are immutable and stateless between
///     calls — every <see cref="Locate" /> is a fresh scan of the machine and
///     nothing is cached. Customize through a with expression.
/// </summary>
public sealed record JdkFinder
{
    /// <summary>Sources consulted in order; candidates reported by several sources
    /// merge into one <see cref="Jvm" /> listing every source. Defaults to no
    /// sources at all — start from <see cref="Default" /> or set this explicitly.</summary>
    public IReadOnlyList<IJvmProvider> Providers { get; init; } = [];

    /// <summary>Collapse candidates that resolve to the same physical directory. Default is true.</summary>
    public bool DeduplicateHomes { get; init; } = true;

    /// <summary>
    ///     Execute each candidate's own java executable, probing its runtime
    ///     properties (runtime/VM name and version, vendor and vendor version,
    ///     architecture, OS name) onto the installation's
    ///     <see cref="Jvm.Executable" />. Adds a
    ///     few hundred milliseconds per installation; failures degrade silently —
    ///     the release-file metadata stands and <see cref="Jvm.Executable" />
    ///     carries the release-derived identity plus
    ///     <see cref="JavaExecutable.StartFailure" />. This governs home-backed
    ///     candidates only: <see cref="LocateExecutables" /> probes its standalone
    ///     candidates regardless (they are absent when executable-path dedup
    ///     matches a home-backed result; clear <see cref="ExecutableDirectories" />
    ///     to skip them entirely). Default is true.
    /// </summary>
    public bool ProbeRuntimeProperties { get; init; } = true;

    /// <summary>
    ///     Directories scanned for a standalone <c>java</c> executable by
    ///     <see cref="LocateExecutables" />: each entry is checked for the
    ///     platform's java executable directly (<c>java</c>, <c>java.exe</c> on
    ///     Windows), not for a <c>bin</c> subdirectory, so the list is PATH-like
    ///     rather than a set of installation prefixes. Relative entries resolve
    ///     against the process working directory. Empty, missing and unreadable
    ///     entries are skipped silently. Defaults to no directories;
    ///     <see cref="Default" /> uses the <c>PATH</c> entries.
    /// </summary>
    public IReadOnlyList<string> ExecutableDirectories { get; init; } = [];

    /// <summary>The shared ready-to-use finder bound to the platform's built-in sources.</summary>
    public static JdkFinder Default { get; } = new()
    {
        Providers = CreateDefaultProviders(),
        ExecutableDirectories = CreateDefaultExecutableDirectories(),
    };

    /// <summary>
    ///     Locates JVMs from all sources, in source order. Every source reports
    ///     before results are produced, so each <see cref="Jvm" /> can list all the
    ///     sources that found it.
    /// </summary>
    public IEnumerable<Jvm> Locate() => Enumerate(this);

    /// <summary>
    ///     Async counterpart of <see cref="Locate" /> for callers that own a
    ///     cancellation token. The discovery stays local I/O; the token buys a prompt
    ///     abort of the runtime probes (the child java processes are killed), and
    ///     release-file reads check the token before starting. Collect-then-merge
    ///     like the sync pipeline.
    /// </summary>
    public async Task<IReadOnlyList<Jvm>> LocateAsync(CancellationToken cancellationToken = default)
    {
        var order = CollectCandidates(this, cancellationToken);

        var results = new Jvm?[order.Count];
        if (ProbeRuntimeProperties)
        {
            // One process per installation is the slow part: probe concurrently,
            // bounded like PLINQ's default, keeping the first-discovery order.
            await Parallel.ForEachAsync(
                    Enumerable.Range(0, order.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                        CancellationToken = cancellationToken,
                    },
                    async (index, token) =>
                        results[index] = await CreateJvmAsync(order[index], probeRuntime: true, token)
                            .ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        else
        {
            for (var index = 0; index < order.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[index] = await CreateJvmAsync(order[index], probeRuntime: false, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return results.OfType<Jvm>().ToArray();
    }

    /// <summary>The per-home unit behind <see cref="LocateAsync" />: the
    /// installation one validated home yields, probing when
    /// <see cref="ProbeRuntimeProperties" /> is on. Null when the release file —
    /// expected to exist on a validated home — turns out to be unreadable.</summary>
    internal Task<Jvm?> LocateHomeAsync(
        string homePath, IReadOnlyList<string> providers, CancellationToken cancellationToken) =>
        CreateJvmAsync((homePath, [.. providers]), ProbeRuntimeProperties, cancellationToken);

    /// <summary>
    ///     Locates java executables directly: every located installation's own
    ///     <see cref="Jvm.Executable" /> plus a standalone <c>java</c> binary found
    ///     in each <see cref="ExecutableDirectories" /> entry. Home-backed results
    ///     honor <see cref="ProbeRuntimeProperties" />; standalone candidates are
    ///     probed — identifying a binary requires running it — unless
    ///     executable-path dedup matches a home-backed result; they carry a
    ///     null <see cref="JavaExecutable.Home" /> when no installation is
    ///     recognized. Home-backed results come first in provider order, then
    ///     standalone candidates in directory order. A standalone candidate that
    ///     neither the probe nor a backing release file identifies as Java is
    ///     omitted; one whose release file supplies <c>JAVA_VERSION</c> still
    ///     appears when the probe failed, carrying
    ///     <see cref="JavaExecutable.StartFailure" />. Results are
    ///     deduplicated by canonical executable path, first occurrence wins —
    ///     independently of <see cref="DeduplicateHomes" />.
    /// </summary>
    public IEnumerable<JavaExecutable> LocateExecutables()
    {
        var seen = new HashSet<string>(PathComparison.Comparer);
        foreach (var jvm in Locate())
            if (seen.Add(GetExecutableDeduplicationKey(jvm.Executable.Path)))
                yield return jvm.Executable;

        foreach (var executable in CollectStandaloneExecutableCandidates(seen)
                     .AsParallel()
                     .AsOrdered()
                     .Select(TryFromExecutable)
                     .OfType<JavaExecutable>())
            yield return executable;
    }

    /// <summary>
    ///     Async twin of <see cref="LocateExecutables" />: the same home projection
    ///     and standalone-directory scan, with concurrent probes that a cancellation
    ///     token kills. Results keep first-discovery order.
    /// </summary>
    public async Task<IReadOnlyList<JavaExecutable>> LocateExecutablesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var jvms = await LocateAsync(cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(PathComparison.Comparer);
        var results = new List<JavaExecutable>(jvms.Count);
        foreach (var jvm in jvms)
            if (seen.Add(GetExecutableDeduplicationKey(jvm.Executable.Path)))
                results.Add(jvm.Executable);

        var candidates = CollectStandaloneExecutableCandidates(seen, cancellationToken);
        if (candidates.Count == 0)
            return results;

        var probed = new JavaExecutable?[candidates.Count];
        await Parallel.ForEachAsync(
                Enumerable.Range(0, candidates.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Environment.ProcessorCount,
                    CancellationToken = cancellationToken,
                },
                async (index, token) =>
                    probed[index] = await TryFromExecutableAsync(candidates[index], token).ConfigureAwait(false))
            .ConfigureAwait(false);

        foreach (var executable in probed)
            if (executable is not null)
                results.Add(executable);

        return results;
    }

    /// <summary>
    ///     Probes the executable at <paramref name="javaExecutablePath" /> — a
    ///     rooted path or a path with a directory separator, absolutized with
    ///     <c>Path.GetFullPath</c>; a bare file name is rejected because the OS
    ///     would resolve it through <c>PATH</c>. The name need not be
    ///     <c>java</c> and no layout requirement is applied. Returns the
    ///     <see cref="JavaExecutable" /> the path yields, or null when it cannot
    ///     be identified as Java — the probe reports no <c>java.version</c> and no
    ///     backing release file supplies one. The home is the binary's own
    ///     reported <c>java.home</c> when the probe ran — authoritative through
    ///     symbolic links and wrapper scripts — falling back to the layout probe
    ///     walking up from the binary; a release file found there fills what the
    ///     binary itself does not report — the values the binary reports take
    ///     precedence. The probe runs the child with JVM-affecting environment
    ///     variables removed, under the built-in 15-second cap (overridable via
    ///     <paramref name="timeout" />). A child that does not run to completion
    ///     carries <see cref="JavaExecutable.StartFailure" /> when a readable
    ///     release file supplies <c>JAVA_VERSION</c>; an unidentified path that
    ///     fails to run yields null, because nothing establishes that it is a
    ///     Java binary.
    /// </summary>
    public JavaExecutable? FromExecutable(string javaExecutablePath, TimeSpan? timeout = null)
    {
        var fullPath = GetFullExecutablePath(javaExecutablePath);
        var outcome = JvmRuntimeProbe.Run(
            fullPath, timeout ?? JvmRuntimeProbe.DefaultTimeout, requireExitSuccess: true,
            sanitizeEnvironment: true);
        var home = DeriveHome(fullPath, outcome);
        var release = home is null ? null : ReleaseFile.TryParse(home);
        if (outcome.Properties?.ContainsKey("java.version") is not true &&
            release?.ContainsKey("JAVA_VERSION") is not true)
            return null;

        return BuildExecutable(fullPath, home is null ? null : new DirectoryInfo(home), release, outcome);
    }

    /// <summary>Async twin of <see cref="FromExecutable" />; a cancellation token
    /// kills the child process and propagates. The child is still killed at the
    /// built-in 15-second cap — bound the wait yourself by passing a token
    /// cancelled earlier (e.g. via <c>CancellationTokenSource.CancelAfter</c>).</summary>
    public async Task<JavaExecutable?> FromExecutableAsync(string javaExecutablePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = GetFullExecutablePath(javaExecutablePath);
        var outcome = await JvmRuntimeProbe.RunAsync(
                fullPath, JvmRuntimeProbe.DefaultTimeout, requireExitSuccess: true, sanitizeEnvironment: true,
                cancellationToken)
            .ConfigureAwait(false);
        var home = DeriveHome(fullPath, outcome);
        var release = home is null ? null : ReleaseFile.TryParse(home);
        if (outcome.Properties?.ContainsKey("java.version") is not true &&
            release?.ContainsKey("JAVA_VERSION") is not true)
            return null;

        return BuildExecutable(fullPath, home is null ? null : new DirectoryInfo(home), release, outcome);
    }

    /// <summary>Validates an explicit executable path and absolutizes it. A bare
    /// file name is rejected because its shell meaning — resolution through
    /// <c>PATH</c> — cannot be represented in
    /// <see cref="JavaExecutable.Path" />; the path must name the binary
    /// directly.</summary>
    private static string GetFullExecutablePath(string javaExecutablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(javaExecutablePath);
        if (!Path.IsPathRooted(javaExecutablePath) &&
            javaExecutablePath.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) < 0)
            throw new ArgumentException(
                "The java executable must be a path, not a bare file name.", nameof(javaExecutablePath));

        return Path.GetFullPath(javaExecutablePath);
    }

    /// <summary>Derives the home of a probed executable: the binary's own
    /// <c>java.home</c> when it ran and named an existing directory —
    /// authoritative through symbolic links and wrapper scripts — otherwise the
    /// layout probe walking up from the binary's location. A pre-9 JDK reports
    /// its inner JRE; when the parent directory is itself a home, the outer JDK
    /// is preferred so javac stays resolvable. Null when neither yields a
    /// home.</summary>
    private static string? DeriveHome(string fullPath, JvmRuntimeProbe.Outcome outcome)
    {
        if (outcome.Properties?.GetValueOrDefault("java.home") is { } reported && Directory.Exists(reported))
        {
            // A pre-9 JDK reports the inner JRE; when that JRE is itself the
            // inner image of an outer JDK, prefer the outer home so javac and
            // the discovery-side Home stay consistent.
            if (Path.GetDirectoryName(reported) is { } outer && JavaHomeLayout.Probe(outer) is not null)
                return outer;

            return reported;
        }

        if (Path.GetDirectoryName(fullPath) is { } directory)
        {
            var home = JavaHomeLayout.Probe(directory)
                       ?? (Path.GetDirectoryName(directory) is { } parentDirectory ? JavaHomeLayout.Probe(parentDirectory) : null);
            if (home is not null)
                return home;
        }

        return null;
    }

    /// <summary>
    ///     Probes a java home directory under any layout
    ///     <see cref="JavaHomeLayout.Probe" /> recognizes — relative paths resolve
    ///     against the process working directory and the returned
    ///     <see cref="Jvm.Home" /> is absolute — running the home's own java
    ///     executable. The returned home is the probed layout root — a JDK 8
    ///     inner-JRE directory stays the inner JRE — and the probe semantics
    ///     (environment, timeout override, precedence) match
    ///     <see cref="FromExecutable" />, with the verdict and enrichment landing
    ///     on <see cref="Jvm.Executable" />. Null when the directory is not a java
    ///     home, or when its release file turns out to be unreadable.
    /// </summary>
    public Jvm? FromHome(string homeDirectory, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);

        var home = JavaHomeLayout.Probe(Path.GetFullPath(homeDirectory));
        if (home is null)
            return null;

        var outcome = JvmRuntimeProbe.Run(
            JavaHomeLayout.JavaExecutablePath(home), timeout ?? JvmRuntimeProbe.DefaultTimeout,
            requireExitSuccess: true, sanitizeEnvironment: true);
        return BuildHomeJvm(home, outcome, ReleaseFile.TryParse(home));
    }

    /// <summary>Async twin of <see cref="FromHome" />; a cancellation token kills
    /// the child process and propagates. The child is still killed at the built-in
    /// 15-second cap — bound the wait yourself by passing a token cancelled
    /// earlier (e.g. via <c>CancellationTokenSource.CancelAfter</c>).</summary>
    public async Task<Jvm?> FromHomeAsync(string homeDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);

        var home = JavaHomeLayout.Probe(Path.GetFullPath(homeDirectory));
        if (home is null)
            return null;

        var outcome = await JvmRuntimeProbe.RunAsync(
                JavaHomeLayout.JavaExecutablePath(home), JvmRuntimeProbe.DefaultTimeout,
                requireExitSuccess: true, sanitizeEnvironment: true, cancellationToken)
            .ConfigureAwait(false);
        return BuildHomeJvm(home, outcome, ReleaseFile.TryParse(home));
    }

    /// <summary>The platform <c>PATH</c> entries, the default standalone executable scan roots.</summary>
    private static string[] CreateDefaultExecutableDirectories()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        return string.IsNullOrWhiteSpace(path)
            ? []
            : path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>The built-in provider set for the current platform, in priority order.</summary>
    private static List<IJvmProvider> CreateDefaultProviders() =>
    [
        new JavaHomeJvmProvider(),
        new PathJvmProvider(),
        new MacOsJvmProvider(),
        new UnixJvmProvider(),
        new FlatpakJvmProvider(),
        new SnapJvmProvider(),
        new HomebrewJvmProvider(),
        new MacPortsJvmProvider(),
        new NixJvmProvider(),
        new WindowsProgramFilesJvmProvider(),
        new WindowsUserProgramsJvmProvider(),
        new WindowsRegistryJvmProvider(),
        new IntelliJJvmProvider(),
        new SdkmanJvmProvider(),
        new AsdfJvmProvider(),
        new MiseJvmProvider(),
        new JenvJvmProvider(),
        new GradleJvmProvider(),
        new JabbaJvmProvider(),
        new CoursierJvmProvider(),
        new CondaJvmProvider(),
        new ScoopJvmProvider(),
    ];

    private static IEnumerable<Jvm> Enumerate(JdkFinder finder)
    {
        // Jvm.Providers lists every source that reported the same directory, so results
        // can only be produced after all providers have reported — the enumeration is
        // a full collect-then-merge pass.
        var order = CollectCandidates(finder, CancellationToken.None);

        // Runtime probing is the slow part (one process per installation): probe
        // candidates concurrently while keeping the first-discovery order. Without
        // probing, stay on the plain sequential pipeline.
        if (finder.ProbeRuntimeProperties)
        {
            return order
                .AsParallel()
                .AsOrdered()
                .Select(entry => CreateJvm(entry.HomePath, entry.Providers, probeRuntime: true))
                .OfType<Jvm>();
        }

        return order
            .Select(entry => CreateJvm(entry.HomePath, entry.Providers, probeRuntime: false))
            .OfType<Jvm>();
    }

    /// <summary>Collects standalone java candidates from
    /// <see cref="ExecutableDirectories" />, skipping entries already seen and
    /// recording each accepted canonical path in <paramref name="seen" />.</summary>
    private List<string> CollectStandaloneExecutableCandidates(
        HashSet<string> seen, CancellationToken cancellationToken = default)
    {
        var candidates = new List<string>();
        foreach (var directory in ExecutableDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(directory))
                continue;

            string candidate;
            try
            {
                candidate = Path.Combine(directory, JavaHomeLayout.JavaExecutableName);
            }
            catch (ArgumentException)
            {
                // A malformed directory must not abort the scan.
                continue;
            }

            if (File.Exists(candidate) && seen.Add(GetExecutableDeduplicationKey(candidate)))
                candidates.Add(candidate);
        }

        return candidates;
    }

    /// <summary>Probes a standalone candidate, treating a malformed or unreadable
    /// path as absent; cancellation is not swallowed.</summary>
    private JavaExecutable? TryFromExecutable(string path)
    {
        try
        {
            return FromExecutable(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException
                or SecurityException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Async twin of <see cref="TryFromExecutable" />.</summary>
    private async Task<JavaExecutable?> TryFromExecutableAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await FromExecutableAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException
                or SecurityException or NotSupportedException)
        {
            return null;
        }
    }

    private static List<(string HomePath, List<string> Providers)> CollectCandidates(
        JdkFinder finder, CancellationToken cancellationToken)
    {
        var order = new List<(string HomePath, List<string> Providers)>();
        var indexByKey = finder.DeduplicateHomes
            ? new Dictionary<string, int>(PathComparison.Comparer)
            : null;

        foreach (var provider in finder.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var candidate in provider.GetJavaHomes())
            {
                if (indexByKey is null)
                {
                    order.Add((candidate, [provider.Name]));
                    continue;
                }

                var key = GetDeduplicationKey(candidate);
                if (indexByKey.TryGetValue(key, out var index))
                {
                    // A repeated candidate from the same source records the name once
                    // (e.g. two PATH entries leading to the same directory).
                    if (!order[index].Providers.Contains(provider.Name))
                        order[index].Providers.Add(provider.Name);
                }
                else
                {
                    indexByKey[key] = order.Count;
                    order.Add((candidate, [provider.Name]));
                }
            }
        }

        return order;
    }

    private static Jvm? CreateJvm(string homePath, IReadOnlyList<string> providers, bool probeRuntime)
    {
        // The provider contract guarantees validated homes, so the release file is
        // expected to exist; parse failures (missing or unreadable) count as no JVM.
        IReadOnlyDictionary<string, string> release;
        try
        {
            release = ReleaseFile.Parse(Path.Combine(homePath, "release"));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // An unreadable release file (access denial, ...) counts as no JVM; one bad directory must not kill the scan.
            return null;
        }

        // The runtime probe executes the installation's own java executable; its
        // verdict and enrichment land on Executable.
        var outcome = probeRuntime ? JvmRuntimeProbe.ProbeWithFailure(homePath) : null;

        return Build(homePath, providers, release, outcome);
    }

    /// <summary>Async twin of <see cref="CreateJvm" /> for cancellation-aware callers;
    /// a cancelled token propagates instead of counting as a broken installation.</summary>
    private static async Task<Jvm?> CreateJvmAsync(
        (string HomePath, List<string> Providers) entry, bool probeRuntime, CancellationToken cancellationToken)
    {
        // The provider contract guarantees validated homes, so the release file is
        // expected to exist; parse failures (missing or unreadable) count as no JVM.
        IReadOnlyDictionary<string, string> release;
        try
        {
            release = ReleaseFile.Parse(Path.Combine(entry.HomePath, "release"), cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // An unreadable release file (access denial, ...) counts as no JVM; one bad directory must not kill the scan.
            return null;
        }

        // The runtime probe executes the installation's own java executable; its
        // verdict and enrichment land on Executable.
        var outcome = probeRuntime
            ? await JvmRuntimeProbe.ProbeWithFailureAsync(entry.HomePath, cancellationToken).ConfigureAwait(false)
            : null;

        return Build(entry.HomePath, entry.Providers, release, outcome);
    }

    private static Jvm Build(
        string homePath,
        IReadOnlyList<string> providers,
        IReadOnlyDictionary<string, string> release,
        JvmRuntimeProbe.Outcome? outcome)
    {
        var executable = BuildExecutable(JavaHomeLayout.JavaExecutablePath(homePath), new DirectoryInfo(homePath),
            release, outcome);
        return Jvm.FromRelease(homePath, executable, release) with { Providers = providers };
    }

    /// <summary>Builds the installation a probed home yields. Null when the release
    /// file — expected to exist on a probed home — is unreadable.</summary>
    private static Jvm? BuildHomeJvm(
        string homePath, JvmRuntimeProbe.Outcome outcome, IReadOnlyDictionary<string, string>? release)
    {
        if (release is null)
            return null;

        var runtime = BuildExecutable(JavaHomeLayout.JavaExecutablePath(homePath), new DirectoryInfo(homePath), release,
            outcome);
        return Jvm.FromRelease(homePath, runtime, release);
    }

    /// <summary>Builds a java runtime dossier: every property probes first and
    /// the release file fills what the binary did not report. The runtime-only
    /// pair stays null when neither side reports it; the VM fields degrade to
    /// the empty string under the same rule.</summary>
    private static JavaExecutable BuildExecutable(
        string javaExecutablePath, DirectoryInfo? home, IReadOnlyDictionary<string, string>? release,
        JvmRuntimeProbe.Outcome? outcome)
    {
        var properties = outcome?.Properties;
        var vendorRaw = NonEmpty(properties?.GetValueOrDefault("java.vendor"))
                        ?? NonEmpty(release?.GetValueOrDefault("IMPLEMENTOR"));

        return new JavaExecutable
        {
            Path = javaExecutablePath,
            Home = home,
            StartFailure = outcome?.Failure,
            Version = JvmVersion.Parse(
                properties?.GetValueOrDefault("java.version") ?? release?.GetValueOrDefault("JAVA_VERSION")),
            VendorRaw = vendorRaw ?? string.Empty,
            Vendor = JvmIdentity.DetectVendor(vendorRaw),
            VendorVersion = NonEmpty(properties?.GetValueOrDefault("java.vendor.version"))
                            ?? NonEmpty(release?.GetValueOrDefault("IMPLEMENTOR_VERSION")) ?? string.Empty,
            OsName = NonEmpty(properties?.GetValueOrDefault("os.name"))
                     ?? NonEmpty(release?.GetValueOrDefault("OS_NAME")) ?? string.Empty,
            Architecture = NonEmpty(properties?.GetValueOrDefault("os.arch"))
                           ?? NonEmpty(release?.GetValueOrDefault("OS_ARCH")) ?? string.Empty,
            RuntimeName = NonEmpty(properties?.GetValueOrDefault("java.runtime.name"))
                          ?? NonEmpty(release?.GetValueOrDefault("JAVA_RUNTIME_NAME")),
            RuntimeVersion = NonEmpty(properties?.GetValueOrDefault("java.runtime.version"))
                             ?? NonEmpty(release?.GetValueOrDefault("JAVA_RUNTIME_VERSION")),
            VmName = NonEmpty(properties?.GetValueOrDefault("java.vm.name"))
                     ?? NonEmpty(release?.GetValueOrDefault("JAVA_VM_NAME")) ?? string.Empty,
            VmVersion = NonEmpty(properties?.GetValueOrDefault("java.vm.version"))
                        ?? NonEmpty(release?.GetValueOrDefault("JAVA_VM_VERSION")) ?? string.Empty,
        };
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    ///     Deduplication key: the canonical path of the home (every path component's
    ///     symbolic link expanded, collapsing Homebrew's opt → Cellar and macOS
    ///     <c>/Library/Java</c> aliases); compared case-insensitively on the
    ///     case-insensitive platforms.
    /// </summary>
    internal static string GetDeduplicationKey(string path)
    {
        try
        {
            return ResolveSymlinks(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or SecurityException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>
    ///     Deduplication key for an executable: the canonical path with every
    ///     directory symlink expanded and the final file symlink resolved, compared
    ///     with the platform comparer. Returns the input when the path cannot be
    ///     canonicalized.
    /// </summary>
    private static string GetExecutableDeduplicationKey(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException)
        {
            return path;
        }

        try
        {
            if (Path.GetDirectoryName(fullPath) is not { } directory)
                return fullPath;

            var candidate = Path.Combine(ResolveSymlinks(directory), Path.GetFileName(fullPath));
            if (File.ResolveLinkTarget(candidate, returnFinalTarget: true) is not { } target)
                return candidate;

            return Path.GetDirectoryName(target.FullName) is { } targetDirectory
                ? Path.Combine(ResolveSymlinks(targetDirectory), Path.GetFileName(target.FullName))
                : target.FullName;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException)
        {
            return fullPath;
        }
    }

    /// <summary>Expands every symbolic link along the path, bounding the chain to avoid link loops.</summary>
    internal static string ResolveSymlinks(string fullPath, int remainingHops = 32)
    {
        if (remainingHops == 0)
            return fullPath;

        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        char[] separators = OperatingSystem.IsWindows()
            ? [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]
            : [Path.DirectorySeparatorChar];
        var segments = fullPath[root.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries);
        var resolved = root;
        for (var index = 0; index < segments.Length; index++)
        {
            resolved = Path.Combine(resolved, segments[index]);
            string? target;
            try
            {
                target = new DirectoryInfo(resolved).LinkTarget;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return fullPath;
            }

            if (target is null)
                continue;

            // The link target may be relative, and the joined remainder may still contain links; re-resolve.
            // ReSharper disable once NullableWarningSuppressionIsUsed
            var targetFull = Path.GetFullPath(target, Path.GetDirectoryName(resolved)!);
            var rest = string.Join(Path.DirectorySeparatorChar, segments[(index + 1)..]);
            var combined = rest.Length == 0 ? targetFull : Path.Combine(targetFull, rest);
            return ResolveSymlinks(combined, remainingHops - 1);
        }

        return fullPath;
    }
}
