using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;

namespace JdkFind.Cli;

internal enum SubCommand
{
    None,
    Info,
    List,
    Completions,
    Env,
    Init,
}

/// <summary>
///     The parsed jdkfind command line. The options and the info/list subcommands
///     are declared on System.CommandLine's root command; Parse drives the
///     framework parser and maps its result onto this type. Classification of the
///     default command's positionals (version prefix vs. bin tool) stays here,
///     because the framework cannot express positionals whose meaning depends on
///     the first character.
/// </summary>
internal sealed class Options
{
    /// <summary>Prose carried at the top of the generated help: usage lines,
    /// selection semantics, stream discipline and exit codes.</summary>
    private const string RootDescription = """
                                           jdkfind [version] [tool] [options]    Print the selected home, or bin/<tool> path
                                           jdkfind [version] -- <command>        Run <command> with JAVA_HOME and bin/ of the selection (exec on Unix, spawn on Windows)
                                           jdkfind info [version] [options]      Print one installation's details
                                           jdkfind list [options]                List all matching installations
                                           jdkfind completions [shell] [options]  Print a shell-completion script (bash, zsh, fish, powershell, nushell)
                                           jdkfind env [version] [--format f]    Print shell code exporting JAVA_HOME of the selection
                                           jdkfind init [shell]                  Print a shell wrapper providing env in the current shell

                                           The version is a numeric prefix (21, 21.0, 21.0.5); the selection is stable —
                                           newest version first, installations with a compiler preferred on ties.

                                           Streams: machine-readable output goes to stdout; the human-readable list and
                                           details go to stderr.

                                           Exit codes: 0 = found, 1 = none found, 2 = usage error, 130 = cancelled;
                                           run mode adds 126/127 when the command cannot be executed or is not found
                                           """;

    private readonly ParseResult _parseResult;
    private readonly CommandTree _tree;
    private readonly VersionOption _versionOption;

    private Options(ParseResult parseResult, CommandTree tree, VersionOption versionOption)
    {
        _parseResult = parseResult;
        _tree = tree;
        _versionOption = versionOption;
    }

    /// <summary>True when the framework's help action was requested (-h/--help).</summary>
    internal bool ShowHelp => _parseResult.Action is HelpAction;

    /// <summary>True when the framework's version action was requested (--version).</summary>
    internal bool ShowVersion => _parseResult.GetResult(_versionOption) is not null;

    internal SubCommand Command { get; private set; }

    /// <summary>Shell named after 'completions' (bash, zsh, fish, powershell,
    /// nushell) or 'init' (the first four), or null to list.</summary>
    internal string? Shell { get; private set; }

    /// <summary>The env output shell (sh, fish or powershell); null means the
    /// POSIX default that bash and zsh share.</summary>
    internal string? Format { get; private set; }

    /// <summary>Positional version prefix (numeric, dot-separated, e.g. "21", "21.0", "21.0.5").</summary>
    internal string? VersionPrefix { get; private set; }

    /// <summary>Positional bin tool name (non-numeric, e.g. "java", "javac") for the default command.</summary>
    internal string? Tool { get; private set; }

    /// <summary>The command and arguments given after '--', or null when no '--' was present.</summary>
    internal IReadOnlyList<string>? CommandArgs { get; private set; }

    internal bool OutputJson { get; private set; }

    internal string? Vendor { get; private set; }

    internal string? Distribution { get; private set; }

    internal string? Architecture { get; private set; }

    internal int? Release { get; private set; }

    internal bool JdkOnly { get; private set; }

    internal bool NoProbe { get; private set; }

    /// <summary>The root command, for services that need the whole tree — the
    /// completion generator walks it.</summary>
    internal RootCommand Root => _tree.Root;

    /// <summary>The selection filters this parse produced, applied identically by
    /// execution and by completion.</summary>
    internal JvmFilters ToFilters() =>
        new(VersionPrefix, Release, JdkOnly, Vendor, Distribution, Architecture);

    /// <summary>Parses the arguments through System.CommandLine — the '--' tail
    /// lands on <see cref="CommandArgs" /> — surfacing the first parse error as an
    /// ArgumentException. The execution is bound later, by
    /// <see cref="InvokeAsync" />.</summary>
    /// <param name="args">The command line, without the program name.</param>
    /// <param name="finder">
    ///     The finder completion sources scan with, or null for the default one;
    ///     tests supply a fixture-backed finder here so a completion request never
    ///     reads the real machine.
    /// </param>
    internal static Options Parse(string[] args, JdkFinder? finder = null)
    {
        var tree = CreateTree(finder);

        // Everything after '--' never reaches the parser: it is the verbatim
        // command for run mode.
        var separator = Array.IndexOf(args, "--");
        var tail = separator < 0 ? null : args[(separator + 1)..];
        var head = separator < 0 ? args : args[..separator];

        var parseResult = tree.Root.Parse(head, new ParserConfiguration { EnablePosixBundling = false });
        if (parseResult.Errors.Count > 0)
            throw new ArgumentException(parseResult.Errors[0].Message);

        // A help token clears subcommand-level parse errors, but unmatched tokens
        // survive it; keep them a usage error (`list --bogus --help` must not print
        // help with exit 0).
        if (parseResult.UnmatchedTokens is { Count: > 0 })
            throw new ArgumentException(parseResult.UnmatchedTokens[0].StartsWith('-')
                ? $"Unknown option '{parseResult.UnmatchedTokens[0]}'."
                : $"Unexpected argument '{parseResult.UnmatchedTokens[0]}'.");

        var options = Map(parseResult, tree);

        if (tail is not null)
        {
            if (options.Command != SubCommand.None)
                throw new ArgumentException("'--' runs a command; it is not valid with subcommands.");
            if (options.Tool is not null)
                throw new ArgumentException("'--' runs a command; the tool positional has no effect with it.");
            if (tail.Length == 0)
                throw new ArgumentException("No command given after '--'.");
            options.CommandArgs = tail;
        }

        return options;
    }

    /// <summary>Assembles the parse-only command tree. A placeholder root action
    /// marks the default command callable for bare `jdkfind`; the real execution
    /// is bound by <see cref="InvokeAsync" /> after parsing.</summary>
    private static CommandTree CreateTree(JdkFinder? finder)
    {
        var operands = new Argument<string[]>("operands")
        {
            Description = "a digit-led value is a version prefix (21, 21.0.5); " +
                          "anything else is a bin tool name (java, javac)",
        };

        var version = new Argument<string?>("version")
        {
            Description = "Numeric version prefix (21, 21.0.5)", Arity = ArgumentArity.ZeroOrOne,
        };

        // The boolean options are switches, not values: ArgumentArity.Zero keeps
        // the generated completion scripts from offering True/False after them.
        var json = new Option<bool>("--json", "-j")
        {
            Description = "Write JSON to stdout (list: array; others: single object)",
            Recursive = true,
            Arity = ArgumentArity.Zero,
        };

        var vendor = new Option<string>("--vendor")
        {
            Description =
                "Filter by vendor substring; matches the normalized vendor and the raw string (case-insensitive)",
            Recursive = true,
        };

        var distribution = new Option<string>("--distribution")
        {
            Description =
                "Filter by distribution substring per the foojay API names (e.g. temurin, zulu, corretto)",
            Recursive = true,
        };

        var architecture = new Option<string>("--arch")
        {
            Description =
                "Filter by architecture substring (case-insensitive); known aliases match too (x86_64/amd64/x64, aarch64/arm64)",
            Recursive = true,
        };

        var release = new Option<string>("--release")
        {
            Description = "Filter by supported javac language level; covers --release/-source/-target compilation",
            Recursive = true,
        };

        var jdkOnly = new Option<bool>("--jdk-only")
        {
            Description = "Only installations that ship a compiler (skip runtimes)",
            Recursive = true,
            Arity = ArgumentArity.Zero,
        };

        var noProbe = new Option<bool>("--no-probe")
        {
            Description = "Skip executing each JVM for runtime properties",
            Recursive = true,
            Arity = ArgumentArity.Zero,
        };

        var info = new Command("info")
        {
            Description = "Print one installation's details",
            // A tool name after info is a usage error, not an ignored token.
            TreatUnmatchedTokensAsErrors = true,
        };
        info.Add(version);

        var list = new Command("list")
        {
            Description = "List all matching installations", TreatUnmatchedTokensAsErrors = true,
        };

        var listVersion = new Argument<string?>("version")
        {
            Description = "Numeric version prefix (21, 21.0.5)", Arity = ArgumentArity.ZeroOrOne,
        };
        list.Add(listVersion);

        var shell = new Argument<string?>("shell")
        {
            Description = "bash, zsh, fish or powershell", Arity = ArgumentArity.ZeroOrOne,
        };

        var completions = new Command("completions")
        {
            Description = "Print a shell-completion script (bash, zsh, fish, powershell, nushell)",
            TreatUnmatchedTokensAsErrors = true,
        };
        completions.Add(shell);

        var envVersion = new Argument<string?>("version")
        {
            Description = "Numeric version prefix (21, 21.0.5)", Arity = ArgumentArity.ZeroOrOne,
        };

        var format = new Option<string>("--format")
        {
            Description = "Output shell for the export lines: sh, fish, or powershell (default sh)",
        };

        var env = new Command("env")
        {
            Description = "Print shell code exporting JAVA_HOME of the selection",
            TreatUnmatchedTokensAsErrors = true,
        };
        env.Add(envVersion);
        env.Add(format);

        var initShell = new Argument<string?>("shell")
        {
            Description = "bash, zsh, fish or powershell", Arity = ArgumentArity.ZeroOrOne,
        };

        var init = new Command("init")
        {
            Description = "Print a shell wrapper providing env in the current shell",
            TreatUnmatchedTokensAsErrors = true,
        };
        init.Add(initShell);

        var root = new RootCommand(RootDescription)
        {
            // Tokens matched by nothing on the default command are usage errors too.
            TreatUnmatchedTokensAsErrors = true,
        };
        root.Add(operands);
        root.Add(json);
        root.Add(vendor);
        root.Add(distribution);
        root.Add(architecture);
        root.Add(release);
        root.Add(jdkOnly);
        root.Add(noProbe);
        root.Add(info);
        root.Add(list);
        root.Add(completions);
        root.Add(env);
        root.Add(init);

        // The root command auto-injects a standard --version option; keep it and
        // let Run dispatch it like the help action.
        var versionOption = (VersionOption)root.Options.Single(option => option is VersionOption);

        var tree = new CommandTree
        {
            Root = root,
            Info = info,
            List = list,
            Completions = completions,
            Env = env,
            Init = init,
            Operands = operands,
            Version = version,
            ListVersion = listVersion,
            EnvVersion = envVersion,
            Format = format,
            Shell = shell,
            InitShell = initShell,
            Json = json,
            Vendor = vendor,
            Distribution = distribution,
            Architecture = architecture,
            Release = release,
            JdkOnly = jdkOnly,
            NoProbe = noProbe,
            VersionOption = versionOption,
        };

        // The help usage line and the generated completion scripts name the
        // command after the installed tool rather than after whatever the
        // running executable happens to be called.
        root.HelpName = Completions.CommandName;

        // Completion sources answer from the tree, so they are wired once the
        // tree is complete. The scan they run is deferred until a source is
        // actually consulted.
        CliCompletions.Attach(tree, finder);

        // Parse-only tree: with subcommands present the framework would demand
        // one of them; the placeholder just marks the root (the default command)
        // callable for bare `jdkfind`. InvokeAsync binds the real execution.
        root.SetAction(_ => 0);

        return tree;
    }

    /// <summary>Maps a successful parse result onto an Options instance.</summary>
    private static Options Map(ParseResult parseResult, CommandTree tree)
    {
        var infoVersion = parseResult.GetValue(tree.Version);
        var listVersion = parseResult.GetValue(tree.ListVersion);
        var envVersion = parseResult.GetValue(tree.EnvVersion);
        var options = new Options(parseResult, tree, tree.VersionOption)
        {
            VersionPrefix = infoVersion is not null ? ValidateVersionPrefix(infoVersion)
                : listVersion is not null ? ValidateVersionPrefix(listVersion)
                : envVersion is not null ? ValidateVersionPrefix(envVersion)
                : null,
            Shell = parseResult.GetValue(tree.Shell) is { } shellText
                ? ValidateShell(shellText, Completions.KnownShells())
                : parseResult.GetValue(tree.InitShell) is { } initShellText
                    ? ValidateShell(initShellText, ShellInit.AvailableShells())
                    : null,
            Format = parseResult.GetValue(tree.Format) is { } formatText ? ValidateFormat(formatText) : null,
            OutputJson = parseResult.GetValue(tree.Json),
            Vendor = parseResult.GetValue(tree.Vendor),
            Distribution = parseResult.GetValue(tree.Distribution),
            Architecture = parseResult.GetValue(tree.Architecture),
            Release = parseResult.GetValue(tree.Release) is { } text ? ParseRelease(text) : null,
            JdkOnly = parseResult.GetValue(tree.JdkOnly),
            NoProbe = parseResult.GetValue(tree.NoProbe),
        };

        foreach (var operand in parseResult.GetValue(tree.Operands) ?? [])
            ParsePositional(options, operand);

        // Mapped after the operand classification so legacy orderings like
        // `jdkfind java list` keep the same result.
        options.Command = parseResult.CommandResult.Command == tree.Info ? SubCommand.Info
            : parseResult.CommandResult.Command == tree.List ? SubCommand.List
            : parseResult.CommandResult.Command == tree.Completions ? SubCommand.Completions
            : parseResult.CommandResult.Command == tree.Env ? SubCommand.Env
            : parseResult.CommandResult.Command == tree.Init ? SubCommand.Init
            : SubCommand.None;

        return options;
    }

    /// <summary>Prints the framework-generated help or version output to stdout;
    /// only meaningful when ShowHelp or ShowVersion is true.</summary>
    internal int RenderFrameworkOutput() => _parseResult.Invoke(new InvocationConfiguration());

    /// <summary>
    ///     Binds the run execution to the parsed commands — the framework's
    ///     termination-signal cancellation token reaches it — and invokes.
    ///     Binding happens after parsing, so the execution receives the fully
    ///     parsed <see cref="Options" /> (including <see cref="CommandArgs" />)
    ///     instead of closing over pre-parse state.
    /// </summary>
    internal Task<int> InvokeAsync(Func<CancellationToken, Task<int>> execute)
    {
        Task<int> Action(ParseResult _, CancellationToken cancellationToken) => execute(cancellationToken);

        _tree.Root.SetAction(Action);
        _tree.Info.SetAction(Action);
        _tree.List.SetAction(Action);
        _tree.Completions.SetAction(Action);
        _tree.Env.SetAction(Action);
        _tree.Init.SetAction(Action);

        return _parseResult.InvokeAsync(new InvocationConfiguration());
    }

    private static void ParsePositional(Options options, string arg)
    {
        if (arg.Length == 0)
            throw new ArgumentException("Unexpected argument ''.");

        // The framework routes option-looking tokens it cannot match into the
        // operand collection; jdkfind's grammar keeps rejecting them as unknown
        // options (exit 2) rather than reading them as tool names.
        if (arg.StartsWith('-'))
            throw new ArgumentException($"Unknown option '{arg}'.");

        // A leading digit makes the positional a version prefix; anything else is a
        // bin tool name for the default command.
        if (char.IsAsciiDigit(arg[0]))
        {
            if (options.VersionPrefix is not null)
                throw new ArgumentException($"Unexpected argument '{arg}'.");

            options.VersionPrefix = ValidateVersionPrefix(arg);
            return;
        }

        if (options.Tool is not null)
            throw new ArgumentException($"Unexpected argument '{arg}'.");

        options.Tool = arg.Contains('/') || arg.Contains('\\') || arg.Contains('=')
            ? throw new ArgumentException($"Invalid tool name '{arg}'.")
            : arg;
    }

    private static string ValidateVersionPrefix(string arg)
    {
        var segments = arg.Split('.');
        if (segments.Length is < 1 or > 3 || segments.Any(s => s.Length == 0 || !s.All(char.IsAsciiDigit)))
            throw new ArgumentException($"Invalid version prefix '{arg}'.");
        if (segments.Any(s => !int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new ArgumentException($"Invalid version prefix '{arg}'.");

        return arg;
    }

    /// <summary>The release filter is a single integer language level — unlike the
    /// version prefix, which may carry up to three dot-separated segments.</summary>
    private static int ParseRelease(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var release)
            ? release
            : throw new ArgumentException($"Invalid release '{text}'.");

    /// <summary>The completions argument must name a shell the CLI knows; a
    /// build that excluded the script reports that at execution time.</summary>
    private static string ValidateShell(string text, IReadOnlyList<string> shells) =>
        shells.Contains(text, StringComparer.OrdinalIgnoreCase)
            ? text.ToLowerInvariant()
            : throw new ArgumentException($"Unknown shell '{text}'. Shells: {string.Join(", ", shells)}.");

    /// <summary>The env output shells; bash and zsh share the sh statements.</summary>
    private static string ValidateFormat(string text) =>
        text.Equals("sh", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("fish", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            ? text.ToLowerInvariant()
            : throw new ArgumentException($"Unknown output format '{text}'. Formats: sh, fish, powershell.");
}
