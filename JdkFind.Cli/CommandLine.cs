using System.Globalization;
using System.Text.Json;

namespace JdkFind.Cli;

internal static class CommandLine
{
    private const int ExitSuccess = 0;
    private const int ExitNotFound = 1;
    private const int ExitUsage = 2;

    /// <summary>POSIX convention for a run ended by SIGINT (128 + 2).</summary>
    private const int ExitCancelled = 130;

    /// <summary>Selection among matching installations: newest version first, then
    /// compiler-carrying installations preferred — stable per machine state.</summary>
    private static readonly Comparer<Jvm> SelectionOrder = Comparer<Jvm>.Create((a, b) =>
    {
        var version = a.Version.CompareTo(b.Version);
        return version != 0 ? version : a.HasCompiler.CompareTo(b.HasCompiler);
    });

    internal static int Run(string[] args) => Run(args, finder: null);

    /// <summary>Injection seam for tests: pass an explicit finder to run against
    /// controlled fixtures instead of the real machine.</summary>
    internal static int Run(string[] args, JdkFinder? finder) =>
        RunAsync(args, finder).GetAwaiter().GetResult();

    /// <summary>
    ///     Async entry point. Dispatch goes through System.CommandLine's invocation so
    ///     the framework's termination-signal token (Ctrl+C, SIGINT, SIGTERM) reaches
    ///     the execution — the locate pipeline (runtime probes, release-file reads)
    ///     honors it. The execution binds after parsing, so it receives the parsed
    ///     <see cref="Options" /> (including the '--' tail) instead of closing over
    ///     pre-parse state.
    /// </summary>
    internal static async Task<int> RunAsync(string[] args, JdkFinder? finder = null)
    {
        Options options;
        try
        {
            options = Options.Parse(args, finder);
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync(exception.Message);
            await Console.Error.WriteLineAsync("Run 'jdkfind --help' for usage.");
            return ExitUsage;
        }

        if (options.ShowHelp || options.ShowVersion)
            return options.RenderFrameworkOutput();

        return await options.InvokeAsync(cancellationToken =>
            ExecuteAsync(options, cancellationToken, finder)).ConfigureAwait(false);
    }

    /// <summary>The action shared by the default command and both subcommands:
    /// runs the locate pipeline and prints or executes the selection.</summary>
    private static async Task<int> ExecuteAsync(
        Options options, CancellationToken cancellationToken, JdkFinder? finder)
    {
        // The completions command generates a script from the command tree and
        // never scans. It must run before the default-finder fallback below
        // (which reads the machine's env and PATH), and the filters and --json
        // do not apply to it — the script itself is the output contract. The
        // init command is the same kind of pure emitter.
        if (options.Command == SubCommand.Completions)
            return WriteCompletions(options);

        if (options.Command == SubCommand.Init)
            return WriteInit(options);

        finder ??= options.NoProbe
            ? JdkFinder.Default with { ProbeRuntimeProperties = false }
            : JdkFinder.Default;

        IReadOnlyList<Jvm> located;
        try
        {
            located = await finder.LocateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled from a termination signal: both streams stay empty.
            return ExitCancelled;
        }

        var matches = located.Where(jvm => MatchesFilters(jvm, options.ToFilters())).ToList();

        if (matches.Count == 0)
            return ExitNotFound;

        // Every default-command mode selects exactly one installation: newest
        // version first, then compiler-carrying preferred, then first-discovered.
        // Same machine state always produces the same selection.
        var chosen = Select(matches)!;

        // Run mode: '-- <command>' executes with the installation's environment
        // instead of printing anything.
        if (options.CommandArgs is { Count: > 0 } command)
            return CommandRunner.RunCommand(chosen, command);

        // --json wins over the human formats on every command.
        if (options.OutputJson)
        {
            if (options.Command == SubCommand.List)
            {
                Console.WriteLine(JsonSerializer.Serialize(
                    matches.Select(JvmInfo.From).ToArray(), CliJsonContext.Default.JvmInfoArray));
            }
            else
            {
                Console.WriteLine(JsonSerializer.Serialize(JvmInfo.From(chosen), CliJsonContext.Default.JvmInfo));
            }

            return ExitSuccess;
        }

        if (options.Command == SubCommand.List)
        {
            TableFormatter.Write(matches, Console.Error);
            return ExitSuccess;
        }

        if (options.Command == SubCommand.Info)
        {
            WriteInfo(chosen, Console.Error);
            return ExitSuccess;
        }

        if (options.Command == SubCommand.Env)
        {
            Console.Out.Write(EnvScript.For(chosen, options.Format));
            return ExitSuccess;
        }

        await Console.Out.WriteLineAsync(options.Tool is null
            ? chosen.Home.FullName
            : ToolPath(chosen, options.Tool));
        return ExitSuccess;
    }

    /// <summary>Serves the completions command: without a shell it lists what
    /// this build carries, otherwise it generates that shell's script from the
    /// command tree and writes it to stdout. A known shell whose script was
    /// excluded at build time is a usage error, distinct from an unknown shell
    /// caught at parse time.</summary>
    private static int WriteCompletions(Options options)
    {
        if (options.Shell is null)
        {
            foreach (var shell in Completions.AvailableShells())
                Console.WriteLine(shell);

            Console.Error.WriteLine("Run 'jdkfind completions <shell>' to print a script.");
            return ExitSuccess;
        }

        var script = Completions.Generate(options.Root, options.Shell);
        if (script is null)
        {
            Console.Error.WriteLine($"No completion script for '{options.Shell}' in this build.");
            return ExitUsage;
        }

        Console.Out.Write(script);
        return ExitSuccess;
    }

    /// <summary>Serves the init command: without a shell it lists the wrappers
    /// this build emits, otherwise it writes the wrapper function verbatim to
    /// stdout for eval/sourcing into the shell's startup file.</summary>
    private static int WriteInit(Options options)
    {
        if (options.Shell is null)
        {
            foreach (var shell in ShellInit.AvailableShells())
                Console.WriteLine(shell);

            Console.Error.WriteLine("Run 'jdkfind init <shell>' to print a wrapper.");
            return ExitSuccess;
        }

        Console.Out.Write(ShellInit.ReadScript(options.Shell));
        return ExitSuccess;
    }

    internal static string ToolPath(Jvm jvm, string? tool)
    {
        if (string.IsNullOrEmpty(tool))
            return jvm.Home.FullName;

        var fileName = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        return Path.Combine(jvm.Home.FullName, "bin", fileName);
    }

    /// <summary>
    ///     A JVM matches the version prefix when its feature version starts with it
    ///     segment-wise. A single-segment prefix compares against the language level,
    ///     so <c>8</c> finds legacy <c>1.8.0_x</c> installations whose core major is 1.
    /// </summary>
    internal static bool MatchesVersion(Jvm jvm, string versionPrefix)
    {
        var segments = versionPrefix.Split('.');
        if (segments.Length == 1)
            return int.Parse(segments[0], CultureInfo.InvariantCulture) == jvm.LanguageVersion;

        var core = jvm.Version.Core;
        for (var index = 0; index < segments.Length; index++)
            if (Segment(core, index) != int.Parse(segments[index], CultureInfo.InvariantCulture))
                return false;

        return true;
    }

    private static int Segment(Version version, int index) => index switch
    {
        0 => version.Major,
        1 => version.Minor,
        2 => Math.Max(version.Build, 0),
        _ => Math.Max(version.Revision, 0),
    };

    internal static bool MatchesFilters(Jvm jvm, in JvmFilters filters) =>
        (filters.VersionPrefix is null || MatchesVersion(jvm, filters.VersionPrefix)) &&
        (filters.Release is null || jvm.SupportsSource(filters.Release.Value)) &&
        (!filters.JdkOnly || jvm.HasCompiler) &&
        MatchesVendorFilter(jvm, filters.Vendor) &&
        MatchesDistributionFilter(jvm, filters.Distribution) &&
        MatchesArchFilter(jvm, filters.Architecture);

    /// <summary>The selection every default-command mode shares: newest version
    /// first, compiler-carrying installations preferred on ties. Same machine
    /// state always produces the same selection.</summary>
    internal static Jvm? Select(IEnumerable<Jvm> matches) =>
        matches.OrderByDescending(jvm => jvm, SelectionOrder).FirstOrDefault();

    /// <summary>
    ///     A JVM passes the vendor filter when the text hits the normalized vendor name
    ///     or the raw IMPLEMENTOR string. Null text means no filtering.
    /// </summary>
    internal static bool MatchesVendorFilter(Jvm jvm, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return true;

        return (jvm.VendorRaw?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
               jvm.Vendor.ToString().Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A JVM passes the distribution filter when the foojay-style name contains the text.</summary>
    internal static bool MatchesDistributionFilter(Jvm jvm, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return true;

        return jvm.Distribution.ToString().Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Architecture aliases whose spellings release files disagree on; a filter
    ///     text naming one member matches installations spelled as any other.
    /// </summary>
    private static readonly string[][] ArchAliases =
    [
        ["x86_64", "amd64", "x64"],
        ["aarch64", "arm64"]
    ];

    /// <summary>
    ///     A JVM passes the architecture filter when the raw OS_ARCH / os.arch value
    ///     contains the text (case-insensitive). A text naming one well-known alias
    ///     (x86_64/amd64/x64, aarch64/arm64) matches every spelling in that group;
    ///     any other text is an ordinary substring match.
    /// </summary>
    internal static bool MatchesArchFilter(Jvm jvm, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return true;

        var architecture = jvm.Executable.Architecture;
        if (string.IsNullOrEmpty(architecture))
            return false;

        // ReSharper disable once VariableHidesOuterVariable
        return ArchAliases.FirstOrDefault(group => group.Contains(text, StringComparer.OrdinalIgnoreCase)) is { } group
            ? group.Any(alias => architecture.Contains(alias, StringComparison.OrdinalIgnoreCase))
            : architecture.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    internal static void WriteInfo(Jvm jvm, TextWriter writer)
    {
        writer.WriteLine($"home: {jvm.Home.FullName}");
        writer.WriteLine($"version: {jvm.Version.Original} (feature {jvm.LanguageVersion?.ToString() ?? "unknown"})");
        writer.WriteLine($"vendor: {jvm.Vendor}");
        writer.WriteLine($"distribution: {jvm.Distribution}");

        if (!string.IsNullOrEmpty(jvm.Executable.RuntimeName))
            writer.WriteLine($"runtime: {jvm.Executable.RuntimeName} {jvm.Executable.RuntimeVersion}");
        if (!string.IsNullOrEmpty(jvm.Executable.VmName))
            writer.WriteLine($"vm: {jvm.Executable.VmName} {jvm.Executable.VmVersion}");
        if (!string.IsNullOrEmpty(jvm.Executable.Architecture))
            writer.WriteLine($"arch: {jvm.Executable.Architecture}");

        writer.WriteLine($"type: {(jvm.HasCompiler ? "jdk" : "jre")}");
        writer.WriteLine($"providers: {string.Join(", ", jvm.Providers)}");
    }
}

/// <summary>
///     The selection filters as a value, so execution and completion apply one
///     definition to the located installations.
/// </summary>
internal readonly record struct JvmFilters(
    string? VersionPrefix,
    int? Release,
    bool JdkOnly,
    string? Vendor,
    string? Distribution,
    string? Architecture);
