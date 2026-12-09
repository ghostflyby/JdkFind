using System.CommandLine;
using System.CommandLine.Completions;
using System.CommandLine.Parsing;
using System.CommandLine.StaticCompletions;

namespace JdkFind.Cli;

/// <summary>
///     The completion values that only exist at runtime. The generated scripts
///     carry the static shape of the command tree; everything that depends on
///     the machine — version prefixes, vendor, distribution and architecture
///     names, the bin tools of the current selection, and the command word of
///     run mode — is answered here through the framework's [suggest] directive.
///     Every answer comes from one local no-probe scan of the installation set,
///     so completion never executes a JVM.
/// </summary>
internal static class CliCompletions
{
    private static readonly string[] Formats = ["sh", "fish", "powershell"];

    /// <summary>
    ///     Marks the symbols whose values are machine state and wires their
    ///     sources. Called while the tree is assembled, so a completion request
    ///     reaching the process for any reason finds the sources in place; the
    ///     scan itself is deferred until a source first runs.
    /// </summary>
    /// <param name="tree">The tree being assembled.</param>
    /// <param name="finder">
    ///     The finder to scan with, or null to use <see cref="JdkFinder.Default" />.
    ///     Tests pass a fixture-backed finder; the parameterless path stays lazy so
    ///     a plain invocation never resolves the default sources.
    /// </param>
    internal static void Attach(CommandTree tree, JdkFinder? finder)
    {
        var scan = new Lazy<IReadOnlyList<Jvm>>(
            () => ((finder ?? JdkFinder.Default) with { ProbeRuntimeProperties = false }).Locate().ToList());

        AttachOperands(tree, scan);

        foreach (var version in new[] { tree.Version, tree.ListVersion, tree.EnvVersion })
        {
            version.IsDynamic = true;
            version.CompletionSources.Add(_ => VersionPrefixes(scan.Value));
        }

        AttachValues(tree.Vendor, scan, jvm => [jvm.Vendor.ToString(), jvm.VendorRaw ?? string.Empty]);
        AttachValues(tree.Distribution, scan, jvm => [jvm.Distribution.ToString()]);
        AttachValues(tree.Architecture, scan, jvm => [jvm.Executable.Architecture ?? string.Empty]);
        AttachValues(tree.Release, scan, jvm => [jvm.LanguageVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty]);

        // The shell names and output formats are this build's own surface, not
        // machine state — but the bash generator renders static argument values
        // with zsh array syntax, so they are answered dynamically like every
        // other value.
        AttachStatic(tree.Shell, Completions.AvailableShells());
        AttachStatic(tree.InitShell, ShellInit.AvailableShells());
        AttachStatic(tree.Format, Formats);
    }

    /// <summary>
    ///     The default command's operands: a version prefix, a bin tool of the
    ///     selection, or — after the run-mode separator — a command word.
    /// </summary>
    private static void AttachOperands(CommandTree tree, Lazy<IReadOnlyList<Jvm>> scan)
    {
        tree.Operands.IsDynamic = true;
        tree.Operands.CompletionSources.Add(context =>
        {
            if (IsRunMode(context.ParseResult))
                return CommandsOnPath(context.WordToComplete);

            return context.WordToComplete is { Length: > 0 } word && char.IsAsciiDigit(word[0])
                ? VersionPrefixes(scan.Value)
                : BinTools(context.ParseResult, tree, scan.Value).Concat(VersionPrefixes(scan.Value));
        });
    }

    private static void AttachStatic(Argument<string?> argument, IEnumerable<string> values)
    {
        argument.IsDynamic = true;
        argument.CompletionSources.Add(_ => values);
    }

    private static void AttachStatic(Option<string> option, IEnumerable<string> values)
    {
        option.IsDynamic = true;
        option.CompletionSources.Add(_ => values);
    }

    private static void AttachValues(
        Option<string> option, Lazy<IReadOnlyList<Jvm>> scan, Func<Jvm, IEnumerable<string>> values)
    {
        option.IsDynamic = true;
        option.CompletionSources.Add(_ => scan.Value
            .SelectMany(values)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
    }

    /// <summary>True when the line carries the run-mode separator; everything
    /// after it is the child command's own command line.</summary>
    private static bool IsRunMode(ParseResult parseResult) =>
        parseResult.Tokens.Any(token => token.Type == TokenType.DoubleDash);

    /// <summary>
    ///     The executables of the selected installation's bin directory — the
    ///     same listing 'jdkfind [version] --no-probe' followed by a bin/ scan
    ///     produced, with the filters on the line applied so the candidates
    ///     belong to the installation the command would actually use.
    /// </summary>
    private static IEnumerable<string> BinTools(
        ParseResult parseResult, CommandTree tree, IReadOnlyList<Jvm> installations)
    {
        var operands = parseResult.GetValue(tree.Operands) ?? [];
        var version = operands.FirstOrDefault(
            operand => operand.Length is > 0 && char.IsAsciiDigit(operand[0]));

        var filters = new JvmFilters(
            version,
            Release: int.TryParse(
                parseResult.GetValue(tree.Release),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var release) ? release : null,
            JdkOnly: parseResult.GetValue(tree.JdkOnly),
            Vendor: parseResult.GetValue(tree.Vendor),
            Distribution: parseResult.GetValue(tree.Distribution),
            Architecture: parseResult.GetValue(tree.Architecture));

        var selected = CommandLine.Select(installations.Where(jvm => CommandLine.MatchesFilters(jvm, filters)));
        if (selected is null)
            return [];

        var bin = Path.Combine(selected.Home.FullName, "bin");
        if (!Directory.Exists(bin))
            return [];

        try
        {
            var tools = new List<string>();
            foreach (var file in Directory.EnumerateFiles(bin))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name) || !IsToolName(name))
                    continue;

                var tool = OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(name) : name;
                if (!string.IsNullOrEmpty(tool))
                    tools.Add(tool);
            }

            return tools.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }
        catch (IOException)
        {
            // An unreadable installation contributes no candidates; completion
            // must never fail the shell.
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A bin entry named like a tool rather than a library: extensionless
    /// on Unix, an executable image on Windows.</summary>
    private static bool IsToolName(string name) =>
        OperatingSystem.IsWindows()
            ? name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            : !name.Contains('.');

    /// <summary>
    ///     The command word of run mode: executable names found on PATH. The
    ///     child command's own argument line is its business, so nothing is
    ///     offered past the first word.
    /// </summary>
    /// <param name="word">The prefix already typed; candidates must start with it.</param>
    /// <param name="searchPath">The PATH-like value to scan; defaults to the process PATH.</param>
    internal static IEnumerable<string> CommandsOnPath(string word, string? searchPath = null)
    {
        var directories = (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
                continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (!IsCommandName(name))
                        continue;

                    var command = OperatingSystem.IsWindows()
                        ? Path.GetFileNameWithoutExtension(name)
                        : name;

                    if (command.StartsWith(word, StringComparison.Ordinal))
                        commands.Add(command);
                }
            }
            catch (IOException)
            {
                // A directory that cannot be read simply contributes nothing.
            }
            catch (UnauthorizedAccessException) { }
        }

        return commands.Order(StringComparer.Ordinal);
    }

    private static bool IsCommandName(string name) =>
        OperatingSystem.IsWindows()
            ? name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
              name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
              name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
              name.EndsWith(".com", StringComparison.OrdinalIgnoreCase)
            : !name.Contains('.');

    /// <summary>
    ///     The version prefixes the grammar accepts, derived from every
    ///     installation's raw release-file version: at most three leading
    ///     all-digit segments, so '1.8.0_402' contributes '1', '1.8' and '1.8.0'
    ///     but never the legacy suffix. Newest first, so the likeliest prefix is
    ///     nearest the cursor.
    /// </summary>
    private static IEnumerable<string> VersionPrefixes(IEnumerable<Jvm> installations) =>
        installations
            .Select(jvm => VersionPrefix(jvm.Version.Original))
            .Where(prefix => prefix.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(prefix => SortKey(prefix))
            .ThenByDescending(prefix => prefix, StringComparer.Ordinal);

    internal static string VersionPrefix(string version)
    {
        var segments = version.Split('.');
        var kept = new List<string>(3);

        foreach (var segment in segments)
        {
            if (kept.Count == 3)
                break;

            var digits = segment.TakeWhile(char.IsAsciiDigit).ToArray();
            if (digits.Length == 0)
                break;

            kept.Add(new string(digits));
        }

        return string.Join('.', kept);
    }

    private static Version SortKey(string prefix) =>
        Version.TryParse(prefix, out var version) ? version : new Version(0, 0);
}
