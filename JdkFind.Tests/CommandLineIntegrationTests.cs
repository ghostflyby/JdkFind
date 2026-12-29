using System.Text.Json;
using JdkFind.Cli;

namespace JdkFind.Tests;

/// <summary>
///     Integration tests driving the real CommandLine.Run entry point with the
///     console streams captured over controlled fixtures — pinning exit codes,
///     stream discipline and the ExitNotFound contract.
/// </summary>
public class CommandLineIntegrationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private sealed class StubJvmProvider(string name, params string[] homes) : IJvmProvider
    {
        public string Name { get; } = name;

        public IEnumerable<string> GetJavaHomes() => homes;
    }

    private JdkFinder StubFinder(params string[] homes) =>
        new() { Providers = [new StubJvmProvider("stub", homes)], ProbeRuntimeProperties = false };

    private static (int ExitCode, string StdOut, string StdErr) RunCli(string[] args, JdkFinder finder)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exitCode = CommandLine.Run(args, finder);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public void DefaultCommand_PrintsSelectedHomeOnStdout()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, stdout, stderr) = RunCli([], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        Assert.Equal(jdk + Environment.NewLine, stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void VersionPositional_SelectsTheMatchingInstallation()
    {
        var jdk21 = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk21");
        var jdk17 = TestJdk.Create(_temp.FullPath, "17.0.2", "jdks", "jdk17");

        var (_, stdout, _) = RunCli(["21"], StubFinder(jdk21, jdk17));

        Assert.Equal(jdk21 + Environment.NewLine, stdout);
    }

    [Fact]
    public void ToolPositional_PrintsTheBinExecutablePath()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (_, stdout, _) = RunCli(["21", "java"], StubFinder(jdk));

        Assert.Equal(Path.Combine(jdk, "bin", JavaHomeLayout.JavaExecutableName) + Environment.NewLine, stdout);
    }

    [Fact]
    public void InfoCommand_PrintsDetailsToStderr_KeepsStdoutEmpty()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, stdout, stderr) = RunCli(["info"], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains($"home: {jdk}", stderr);
        Assert.Contains("version: 21.0.5 (feature 21)", stderr);
        Assert.Contains("type: jre", stderr);
    }

    [Fact]
    public void ListCommand_WritesTableToStderr_KeepsStdoutEmpty()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, stdout, stderr) = RunCli(["list"], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("VERSION", stderr);
        Assert.Contains(jdk, stderr);
    }

    [Fact]
    public void ListCommand_ShowsTheProbedVersionWhenReleaseOmitsIt()
    {
        if (OperatingSystem.IsWindows())
            return; // The fake java executable is a POSIX shell script.

        var home = Path.Combine(_temp.FullPath, "jdks", "probe-only");
        Directory.CreateDirectory(Path.Combine(home, "bin"));
        var java = Path.Combine(home, "bin", JavaHomeLayout.JavaExecutableName);
        File.WriteAllText(java, "#!/bin/sh\necho '    java.version = 25.0.4-internal' >&2\n");
        File.SetUnixFileMode(java, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(home, "release"), "OS_ARCH=\"amd64\"\n");

        var finder = new JdkFinder { Providers = [new StubJvmProvider("stub", home)] };
        var (exitCode, stdout, stderr) = RunCli(["list"], finder);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("25.0.4-internal", stderr);
    }

    [Fact]
    public void JsonCommand_WritesSingleObjectToStdout()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, stdout, stderr) = RunCli(["--json"], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        Assert.StartsWith("{", stdout);
        Assert.Contains("\"home\"", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void ListJson_WritesAnArrayToStdout()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (_, stdout, _) = RunCli(["list", "--json"], StubFinder(jdk));

        Assert.StartsWith("[", stdout);
        Assert.EndsWith("]" + Environment.NewLine, stdout);
        using var doc = JsonDocument.Parse(stdout);
        var first = doc.RootElement[0];
        Assert.Equal(15, first.EnumerateObject().Count());
        Assert.False(first.TryGetProperty("executable", out _));
    }

    [Fact]
    public void EnvCommand_PrintsThePosixExport()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, stdout, stderr) = RunCli(["env"], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        // The output contract is a literal LF on every platform: a CR would
        // leak into the evaluated JAVA_HOME value.
        Assert.Equal($"export JAVA_HOME='{jdk}'\n", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void EnvCommand_VersionPrefix_SelectsTheMatchingInstallation()
    {
        var jdk21 = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk21");
        var jdk17 = TestJdk.Create(_temp.FullPath, "17.0.2", "jdks", "jdk17");

        var (_, stdout, _) = RunCli(["env", "17"], StubFinder(jdk21, jdk17));

        Assert.StartsWith("export JAVA_HOME='", stdout);
        Assert.Contains(Path.Combine(_temp.FullPath, "jdks", "jdk17"), stdout);
        Assert.DoesNotContain(Path.Combine(_temp.FullPath, "jdks", "jdk21"), stdout);
    }

    [Fact]
    public void EnvCommand_Formats_SelectTheStatementSyntax()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (_, fish, _) = RunCli(["env", "--format", "fish"], StubFinder(jdk));
        Assert.StartsWith("set -gx JAVA_HOME '", fish);
        // fish doubles the backslashes a Windows home carries.
        Assert.Contains(jdk.Replace("\\", "\\\\"), fish);

        var (_, powershell, _) = RunCli(["env", "--format", "powershell"], StubFinder(jdk));
        Assert.StartsWith("$env:JAVA_HOME = '", powershell);
        // PowerShell keeps the backslashes of the home as-is.
        Assert.Contains(jdk, powershell);
    }

    [Fact]
    public void EnvCommand_FormatRejectsUnknownShells()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (exitCode, _, stderr) = RunCli(["env", "--format", "bash"], StubFinder(jdk));

        Assert.Equal(2, exitCode);
        Assert.Contains("sh, fish, powershell", stderr);
    }

    [Fact]
    public void EnvCommand_NoMatch_ExitsNotFoundWithEmptyOutput()
    {
        // The silent-exit contract is shared with every other locating command.
        var (exitCode, stdout, stderr) = RunCli(["env"], StubFinder("/nonexistent/jdk"));

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void InitCommand_WithoutShell_ListsWhatThisBuildEmits()
    {
        var (exitCode, stdout, stderr) = RunCli(["init"], StubFinder());

        Assert.Equal(0, exitCode);
        Assert.Contains("bash", stdout);
        Assert.Contains("zsh", stdout);
        Assert.Contains("fish", stdout);
        Assert.Contains("powershell", stdout);
        Assert.Contains("Run 'jdkfind init <shell>' to print a wrapper.", stderr);
    }

    [Fact]
    public void InitCommand_PrintsTheWrapperVerbatim()
    {
        var (exitCode, stdout, stderr) = RunCli(["init", "zsh"], StubFinder());

        Assert.Equal(0, exitCode);
        Assert.Contains("jdkfind env --format sh", stdout);
        Assert.Contains("JDKFIND_BIN", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void InitCommand_UnknownShell_IsAUsageError()
    {
        var (exitCode, _, stderr) = RunCli(["init", "tcsh"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Contains("Shells: bash, zsh, fish, powershell", stderr);
    }

    [Fact]
    public void JsonCommand_UnknownVmFields_SerializeEmptyNotMissing()
    {
        // The fixture's release file carries no JAVA_VM_*/JAVA_RUNTIME_* keys, and
        // probing is off: the runtime pair serializes as null while the VM pair
        // degrades to the empty string — both keys stay present.
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        var (_, stdout, _) = RunCli(["--json", "--no-probe"], StubFinder(jdk));

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("executable", out _));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("runtimeName").ValueKind);
        Assert.Equal(JsonValueKind.String, root.GetProperty("vmName").ValueKind);
        Assert.Equal(string.Empty, root.GetProperty("vmName").GetString());
    }

    [Fact]
    public void NoMatches_ReturnsExitNotFoundWithEmptyStreams()
    {
        var (exitCode, stdout, stderr) = RunCli([], StubFinder());

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void UsageError_ReturnsExit2WithMessageOnStderr()
    {
        var (exitCode, stdout, stderr) = RunCli(["--bogus"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("--bogus", stderr);
    }

    [Fact]
    public void UsageErrorWithHelp_StillReturnsExit2()
    {
        var (exitCode, stdout, stderr) = RunCli(["--bogus", "--help"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("--bogus", stderr);
    }

    [Fact]
    public void SubcommandUsageErrorWithHelp_StillReturnsExit2()
    {
        // The framework's help action clears subcommand-level parse errors; the
        // unmatched token must stay fatal instead of printing help with exit 0.
        var (exitCode, stdout, stderr) = RunCli(["list", "--bogus", "--help"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("--bogus", stderr);
    }

    [Fact]
    public void Help_WritesUsageToStdout_ReturnsZero()
    {
        var (exitCode, stdout, stderr) = RunCli(["--help"], StubFinder());

        Assert.Equal(0, exitCode);
        // The section titles come from System.CommandLine and follow the OS
        // locale; assert on the description prose, which is always English.
        Assert.Contains("jdkfind list [options]", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void VersionOption_WritesVersionToStdout_ReturnsZero()
    {
        var (exitCode, stdout, stderr) = RunCli(["--version"], StubFinder());

        Assert.Equal(0, exitCode);
        Assert.NotEqual(string.Empty, stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void JdkOnly_DropsRuntimeOnlyInstallations()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");
        File.WriteAllText(Path.Combine(jdk, "bin", JavaHomeLayout.CompilerExecutableName), string.Empty);
        var runtime = TestJdk.Create(_temp.FullPath, "17.0.2", "jdks", "jre");
        var finder = StubFinder(jdk, runtime);

        var jdkOnly = RunCli(["--jdk-only"], finder);

        Assert.Equal(0, jdkOnly.ExitCode);
        Assert.Equal(jdk + Environment.NewLine, jdkOnly.StdOut);

        // list is the only multi-installation output: the table goes to stderr
        // (1 header row + 2 data rows).
        var listed = RunCli(["list"], finder);
        Assert.Equal(string.Empty, listed.StdOut);
        Assert.Contains("VERSION", listed.StdErr);
        Assert.Contains(jdk, listed.StdErr);
        Assert.Contains(runtime, listed.StdErr);
    }

    [Fact]
    public void VendorFilter_HitsDisplayAndRawSurfaces()
    {
        var jdk = TestJdk.CreateWithImplementor(_temp.FullPath, "21.0.5", "Azul Systems, Inc.", "jdks", "azul");
        var finder = StubFinder(jdk);

        Assert.Equal(0, RunCli(["--vendor", "azul"], finder).ExitCode);
        Assert.Equal(1, RunCli(["--vendor", "nomatch"], finder).ExitCode);
    }

    [Fact]
    public void DefaultCommand_GaLtsBuild_OutranksBareReleaseOfSameNumber()
    {
        // "+9-LTS" is a GA build; it must win over the bare release and over an
        // earlier build of the same release instead of sinking below them.
        var lts = TestJdk.Create(_temp.FullPath, "21.0.5+9-LTS", "jdks", "lts");
        var bare = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "bare");
        var earlier = TestJdk.Create(_temp.FullPath, "21.0.5+8", "jdks", "earlier");

        // Discovery order puts the losers first, so ordering decides the selection.
        var (exitCode, stdout, _) = RunCli([], StubFinder(bare, earlier, lts));

        Assert.Equal(0, exitCode);
        Assert.Equal(lts + Environment.NewLine, stdout);
    }

    [Fact]
    public void JsonCommand_GaLtsBuild_IsNotPrerelease()
    {
        var lts = TestJdk.Create(_temp.FullPath, "21.0.5+9-LTS", "jdks", "lts");

        var (_, stdout, _) = RunCli(["--json"], StubFinder(lts));

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal("21.0.5+9-LTS", root.GetProperty("version").GetString());
        Assert.False(root.GetProperty("prerelease").GetBoolean());
    }

    [Fact]
    public void DefaultCommand_ZeroFilledComponents_AreTheSameVersion()
    {
        // 17.0.2 and 17.0.2.0 are the same version: neither outranks the other,
        // so the first-discovered installation stays the selection.
        var plain = TestJdk.Create(_temp.FullPath, "17.0.2", "jdks", "plain");
        var padded = TestJdk.Create(_temp.FullPath, "17.0.2.0", "jdks", "padded");
        var finder = StubFinder(plain, padded);

        var (exitCode, stdout, _) = RunCli([], finder);

        Assert.Equal(0, exitCode);
        Assert.Equal(plain + Environment.NewLine, stdout);
    }

    [Fact]
    public void CompletionsCommand_NoShell_ListsCarriedShellsOnStdout()
    {
        var (exitCode, stdout, stderr) = RunCli(["completions"], StubFinder());

        Assert.Equal(0, exitCode);
        // The registry order is part of the contract; the default build
        // generates every script.
        Assert.Equal(
            ["bash", "zsh", "fish", "powershell", "nushell"],
            stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("jdkfind completions", stderr);
    }

    [Theory]
    [InlineData("bash", "complete -F _jdkfind jdkfind")]
    [InlineData("zsh", "#compdef jdkfind")]
    [InlineData("fish", "complete -c jdkfind")]
    [InlineData("powershell", "Register-ArgumentCompleter")]
    [InlineData("nushell", "export extern \"jdkfind\"")]
    [InlineData("BASH", "complete -F _jdkfind jdkfind")]
    public void CompletionsCommand_Shell_WritesGeneratedScriptToStdout(string shell, string marker)
    {
        var (exitCode, stdout, stderr) = RunCli(["completions", shell], StubFinder());

        Assert.Equal(0, exitCode);
        Assert.Contains(marker, stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void Suggestion_Directive_RunModeOffersTheSelectionBinTools()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        // The command word after '--' runs with JAVA_HOME/bin prepended, so the
        // candidates are that installation's own tools.
        var (exitCode, stdout, _) = RunCli(["[suggest:11]", "jdkfind -- "], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        Assert.Contains(Path.GetFileNameWithoutExtension(JavaHomeLayout.JavaExecutableName), stdout);
    }

    [Fact]
    public void CompletionsCommand_UnknownShell_IsAUsageError()
    {
        var (exitCode, stdout, stderr) = RunCli(["completions", "tcsh"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("Unknown shell 'tcsh'", stderr);
    }

    [Fact]
    public void CompletionsCommand_IgnoresJsonFlag_ScriptIsTheOutputContract()
    {
        var (exitCode, stdout, _) = RunCli(["completions", "bash", "--json"], StubFinder());

        Assert.Equal(0, exitCode);
        Assert.StartsWith("#!/usr/bin/env bash", stdout);
    }

    [Fact]
    public void Suggestion_Directive_OffersVersionPrefixesAndBinTools()
    {
        var jdk = TestJdk.Create(_temp.FullPath, "21.0.5", "jdks", "jdk");

        // The generated scripts call back into the process with the framework's
        // [suggest] directive; the values come from one no-probe scan of the
        // fixtures, so the completion never executes a JVM.
        var (exitCode, stdout, _) = RunCli(["[suggest:9]", "jdkfind "], StubFinder(jdk));

        Assert.Equal(0, exitCode);
        var suggestions = stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("21.0.5", suggestions);
        // Tools are offered by the name the user types, without the .exe suffix.
        Assert.Contains(Path.GetFileNameWithoutExtension(JavaHomeLayout.JavaExecutableName), suggestions);
    }

    [Fact]
    public void CompletionsCommand_RunModeSeparator_IsAUsageError()
    {
        var (exitCode, stdout, stderr) = RunCli(["completions", "bash", "--", "ls"], StubFinder());

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("'--' runs a command", stderr);
    }

    public void Dispose() => _temp.Dispose();
}
