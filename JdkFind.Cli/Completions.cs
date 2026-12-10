using System.CommandLine;
using System.CommandLine.StaticCompletions;
using System.Reflection;

namespace JdkFind.Cli;

/// <summary>
///     The shell-completion scripts, generated from the command tree by
///     System.CommandLine.StaticCompletions. Each entry maps the shell name the
///     command accepts to the provider that emits its script; the values that
///     only exist at runtime are served back through the framework's [suggest]
///     directive by <see cref="CliCompletions" />. A packaging build can drop
///     shells via the JdkFindCompletionsExclude MSBuild property, which the
///     project file records as assembly metadata, so which scripts actually
///     exist is resolved at runtime, not assumed.
/// </summary>
internal static class Completions
{
    /// <summary>
    ///     The command name the generated scripts complete. The providers name the
    ///     command — and the shell function that carries its logic — after
    ///     <c>RootCommand.Name</c>, which is derived from argv[0]: under
    ///     'dotnet run', through a rename, or in the test host that is not the
    ///     installed command name. Scripts are installed for the command users
    ///     type, so the name is normalized on the way out.
    /// </summary>
    internal const string CommandName = "jdkfind";

    /// <summary>The bash subshell the provider forgets to spell as one.</summary>
    private const string BrokenBashSubshell = "\"(${COMP_WORDS[0]} \"[suggest:";

    /// <summary>The command substitution the repair above installs.</summary>
    private const string FixedBashSubshell = "\"$(${COMP_WORDS[0]} \"[suggest:";

    /// <summary>Assembly metadata key carrying the excluded shell names.</summary>
    private const string ExcludeMetadataKey = "JdkFind.CompletionsExclude";

    /// <summary>
    ///     The accepted shell names in registry order, paired with the
    ///     System.CommandLine.StaticCompletions provider key they map to. The
    ///     names are jdkfind's own contract and outlive the providers: 'powershell'
    ///     is the spelling init and --format use, while the provider is keyed
    ///     'pwsh'.
    /// </summary>
    private static readonly (string Shell, string Provider)[] Registry =
    [
        ("bash", ShellNames.Bash),
        ("zsh", ShellNames.Zsh),
        ("fish", ShellNames.Fish),
        ("powershell", ShellNames.PowerShell),
        ("nushell", ShellNames.Nushell),
    ];

    private static readonly HashSet<string> Excluded = ReadExcluded();

    /// <summary>The shells whose script this build offers, in registry order.</summary>
    internal static IReadOnlyList<string> AvailableShells() =>
        Registry.Where(entry => !Excluded.Contains(entry.Shell))
            .Select(entry => entry.Shell)
            .ToList();

    /// <summary>The canonical shell names, whether or not this build offers them.</summary>
    internal static IReadOnlyList<string> KnownShells() =>
        Registry.Select(entry => entry.Shell).ToList();

    /// <summary>Returns the generated script for a known shell, or null when
    /// this build excluded it.</summary>
    internal static string? Generate(Command root, string shell)
    {
        var entry = Registry.FirstOrDefault(
            candidate => candidate.Shell.Equals(shell, StringComparison.OrdinalIgnoreCase));

        if (entry.Shell is null || Excluded.Contains(entry.Shell))
            return null;

        var script = CompletionsCommandParser.ShellProviders[entry.Provider].GenerateCompletions(root);

        // The providers mix their own LF-terminated output with string constants
        // compiled from CRLF sources, and the stray carriage returns break zsh
        // outright (a 'fi' line with a trailing CR is a parse error) and make bash
        // run empty commands. Normalize before anything else.
        // dotnet/command-line-api#2911
        script = script.ReplaceLineEndings("\n");

        if (entry.Provider == ShellNames.Bash)
            script = RepairBashDynamicOptions(script);
        else if (entry.Provider == ShellNames.Zsh)
            script = RepairZshSuggestState(script);

        // Run mode is the one position the framework cannot express: the words
        // after '--' belong to another command, so each shell gets a dispatcher
        // wrapped around the generated entry point.
        return CompletionRunMode.Wrap(entry.Provider, Rename(script, root.Name));
    }

    /// <summary>
    ///     System.CommandLine.StaticCompletions 3.0.1 emits the dynamic-option
    ///     branch of the bash script as a bare subshell — <c>"(\${COMP_WORDS[0]}
    ///     "[suggest:...]" ...)"</c> — instead of a command substitution, so the
    ///     branch hands bash a literal string and a dynamic option completes to
    ///     nothing. Restore the missing <c>$</c>. The pattern cannot match the
    ///     positional branch, which is already spelled <c>$(...)</c>, and a
    ///     provider that fixes this upstream simply stops matching.
    ///     dotnet/command-line-api#2909
    /// </summary>
    private static string RepairBashDynamicOptions(string script) =>
        script.Replace(BrokenBashSubshell, FixedBashSubshell, StringComparison.Ordinal);

    /// <summary>
    ///     The zsh provider assigns <c>original_args</c> — the line the
    ///     [suggest] callback replays — *after* the state dispatch that reads it,
    ///     so the root-level dynamic completion calls the application with an
    ///     empty command line and returns nothing. The assignment belongs between
    ///     the <c>_arguments</c> call that populates <c>line</c> and the first
    ///     <c>case $state in</c> that consumes it; move it there. A provider that
    ///     already orders these correctly leaves the declaration ahead of the
    ///     dispatch and is left untouched.
    ///     dotnet/command-line-api#2910
    /// </summary>
    private static string RepairZshSuggestState(string script)
    {
        const string marker = "local original_args=\"";
        const string dispatch = "case $state in";

        var declarationIndex = script.IndexOf(marker, StringComparison.Ordinal);
        var dispatchIndex = script.IndexOf(dispatch, StringComparison.Ordinal);
        if (declarationIndex < 0 || dispatchIndex < 0)
            return script;

        var declarationStart = script.LastIndexOf('\n', declarationIndex) + 1;
        if (declarationStart < dispatchIndex)
            return script;

        var declarationEnd = script.IndexOf('\n', declarationIndex);
        if (declarationEnd < 0)
            return script;

        var declaration = script[declarationStart..(declarationEnd + 1)];
        var remaining = script.Remove(declarationStart, declaration.Length);
        var dispatchStart = remaining.LastIndexOf('\n', remaining.IndexOf(dispatch, StringComparison.Ordinal)) + 1;
        return remaining.Insert(dispatchStart, declaration);
    }

    private static string Rename(string script, string name) =>
        name.Length == 0 || string.Equals(name, CommandName, StringComparison.Ordinal)
            ? script
            : script.Replace(name, CommandName, StringComparison.Ordinal);

    private static HashSet<string> ReadExcluded()
    {
        var value = typeof(Completions).Assembly
            .GetCustomAttributes(typeof(AssemblyMetadataAttribute), inherit: false)
            .OfType<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == ExcludeMetadataKey)?.Value;

        if (string.IsNullOrWhiteSpace(value))
            return [];

        return new HashSet<string>(
            value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(shell => shell.ToLowerInvariant()),
            StringComparer.Ordinal);
    }
}
