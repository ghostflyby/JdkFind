using System.CommandLine;
using System.CommandLine.StaticCompletions;
using JdkFind.Cli;

namespace JdkFind.Tests;

/// <summary>
///     Pins the completion scripts: the generated shape per shell, the repairs
///     the 3.0.1 provider output needs before it is usable, and the value
///     derivation that feeds the [suggest] callbacks.
/// </summary>
public class CompletionsTests
{
    private static RootCommand Root()
    {
        // A tree with one dynamic argument: the providers only emit their state
        // dispatch (and the [suggest] plumbing) when a symbol opts in.
        var root = new RootCommand("test command");
        var operands = new Argument<string[]>("operands") { IsDynamic = true };
        operands.CompletionSources.Add(_ => ["value"]);
        root.Add(operands);

        var filter = new Option<string>("--vendor") { IsDynamic = true };
        filter.CompletionSources.Add(_ => ["value"]);
        root.Add(filter);
        return root;
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    [InlineData("powershell")]
    [InlineData("nushell")]
    public void Generate_ProducesUnixLineEndings(string shell)
    {
        // The provider mixes its own LF output with CRLF string constants; a
        // stray carriage return is a parse error in zsh and corrupts the
        // trailing 'complete' line in bash.
        var script = Completions.Generate(Root(), shell);

        Assert.NotNull(script);
        Assert.DoesNotContain('\r', script);
    }

    [Theory]
    [InlineData("bash", "complete -F _jdkfind jdkfind")]
    [InlineData("zsh", "#compdef jdkfind")]
    [InlineData("fish", "complete -c jdkfind")]
    [InlineData("powershell", "Register-ArgumentCompleter")]
    [InlineData("nushell", "export extern \"jdkfind\"")]
    public void Generate_NamesTheInstalledCommand(string shell, string marker)
    {
        // The providers name the command after RootCommand.Name, which is the
        // running executable — the test host here. Scripts are installed for
        // the command users type, so they carry the tool's name.
        var script = Completions.Generate(Root(), shell);

        Assert.NotNull(script);
        Assert.Contains(marker, script);
    }

    [Fact]
    public void Generate_Bash_DynamicOptionsInvokeTheApplication()
    {
        // 3.0.1 emits the dynamic-option branch as a bare subshell, which hands
        // bash a literal string instead of the suggestions.
        var script = Completions.Generate(Root(), "bash")!;

        Assert.Contains("\"$(${COMP_WORDS[0]} \"[suggest:", script);
        Assert.DoesNotContain("\"(${COMP_WORDS[0]} \"[suggest:", script);
    }

    [Fact]
    public void Generate_Zsh_AssignsTheSuggestLineBeforeTheStateDispatch()
    {
        // 3.0.1 reads original_args in the suggest state before assigning it,
        // so the root-level callback replays an empty command line.
        var script = Completions.Generate(Root(), "zsh")!;

        var declaration = script.IndexOf("local original_args=", StringComparison.Ordinal);
        var dispatch = script.IndexOf("case $state in", StringComparison.Ordinal);
        var use = script.IndexOf("[suggest:", StringComparison.Ordinal);

        Assert.True(declaration >= 0, "the suggest line is never captured");
        Assert.True(dispatch >= 0, "the state dispatch is missing");
        Assert.True(declaration < dispatch, "original_args is assigned after the state dispatch reads it");
        Assert.True(declaration < use, "original_args is assigned after its first use");
    }

    [Theory]
    [InlineData("bash", "complete -F _jdkfind jdkfind", "complete -F _jdkfind_run_mode jdkfind")]
    [InlineData("zsh", "#compdef jdkfind", "compdef _jdkfind_run_mode jdkfind")]
    [InlineData("fish", "complete -c jdkfind -f -a '(_jdkfind)'", "complete -c jdkfind -f -a '(__jdkfind_run_mode)'")]
    public void Generate_WrapsRunModeAroundTheGeneratedEntryPoint(
        string shell, string generated, string dispatcher)
    {
        // Run mode is the one position the framework cannot express: the words
        // after '--' belong to another command, so a dispatcher is registered
        // after the generated one (last registration wins).
        var script = Completions.Generate(Root(), shell)!;

        Assert.Contains(generated, script);
        Assert.Contains(dispatcher, script);
        Assert.True(
            script.LastIndexOf(dispatcher, StringComparison.Ordinal) >
            script.IndexOf(generated, StringComparison.Ordinal),
            "the run-mode dispatcher must be registered after the generated completer");
    }

    [Fact]
    public void Generate_PowerShell_KeepsTheGeneratedCompleterCallable()
    {
        // PowerShell replaces a native completer rather than chaining it, so the
        // generated block is moved into a variable and the dispatcher forwards to
        // it for every position that is not run mode.
        var script = Completions.Generate(Root(), "powershell")!;

        var block = script.IndexOf("$jdkfindGenerated = {", StringComparison.Ordinal);
        var registration = script.IndexOf(
            "Register-ArgumentCompleter -Native -CommandName 'jdkfind'", StringComparison.Ordinal);

        Assert.True(block >= 0, "the generated completer is not kept");
        Assert.True(registration > block, "the dispatcher is not registered after the generated completer");
        Assert.Contains("& $jdkfindGenerated $wordToComplete $commandAst $cursorPosition", script);
        Assert.Contains("TabExpansion2 -inputScript $tail", script);
    }

    [Fact]
    public void KnownShells_KeepTheRegistryOrder()
    {
        // The order is part of the 'completions' contract, and the names are
        // jdkfind's own ('powershell'), not the providers' ('pwsh').
        Assert.Equal(
            ["bash", "zsh", "fish", "powershell", "nushell"],
            Completions.KnownShells());
    }

    [Theory]
    [InlineData("21", "21")]
    [InlineData("21.0.5", "21.0.5")]
    [InlineData("1.8.0_402", "1.8.0")]
    [InlineData("17.0.9+9", "17.0.9")]
    [InlineData("23-ea", "23")]
    [InlineData("21.0.5.1", "21.0.5")]
    [InlineData("nonsense", "")]
    public void VersionPrefix_KeepsAtMostThreeNumericSegments(string version, string expected) =>
        Assert.Equal(expected, CliCompletions.VersionPrefix(version));
}
