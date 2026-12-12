# JdkFind

Locate installed JDKs on Windows, macOS and Linux — a .NET library (`JdkFind`, zero third-party dependencies, trim/AOT-compatible) and the
`jdkfind` dotnet tool (`JdkFind.Cli`).

## Install

```bash
dotnet tool install --global JdkFind.Cli
```

## CLI usage

```console
$ jdkfind                                        # newest home (stdout)
$ jdkfind 21                                     # newest 21.x home
$ jdkfind 8                                      # feature level; matches legacy 1.8.0_x installs
$ jdkfind 21 -- java -version                    # run with JAVA_HOME and bin/ (or jre/bin) of the selection
$ jdkfind 21 java                                # newest 21.x bin/java
$ jdkfind info 21                                # one installation's details (stderr)
$ jdkfind list                                   # human-readable table (stderr)
$ jdkfind list --json                            # all installations as JSON (stdout)
$ jdkfind list --distribution corretto           # filter by foojay distribution name
$ jdkfind list --arch x64                        # filter by architecture substring
$ jdkfind completions bash                       # print a completion script (bash, zsh, fish, powershell)
```

`--arch` matches case-insensitively, with aliases grouped (`x86_64`/`amd64`/`x64`, `aarch64`/`arm64`). Each installation's java is
run once to enrich metadata; failures fall back silently to the release file.

## Shell completions

`jdkfind completions <shell>` prints a completion script for `bash`, `zsh`,
`fish` or `powershell`. It completes subcommands, option values, installed
versions, and (after `--`) the child command itself; dynamic values come from
a `jdkfind list --json --no-probe` scan, so no runtime is probed.

- **bash** — `jdkfind completions bash > ~/.local/share/bash-completion/completions/jdkfind`
- **zsh** — `jdkfind completions zsh > ~/.zfunc/_jdkfind`, or
  `eval "$(jdkfind completions zsh)"` after `compinit`
- **fish** — `jdkfind completions fish > ~/.config/fish/completions/jdkfind.fish`
- **PowerShell** — `Invoke-Expression (jdkfind completions powershell)` in `$PROFILE`

The scripts are embedded from
[`JdkFind.Cli/completions`](JdkFind.Cli/completions); a packaging build can
exclude shells with the `JdkFindCompletionsExclude` MSBuild property.

## Shell integration

`jdkfind env [version]` prints shell code exporting `JAVA_HOME`; with the
wrapper from `jdkfind init`, plain `jdkfind env 21` also prepends the
installation's `bin` to `PATH` and removes the previously managed entry.

- **bash** — `eval "$(jdkfind init bash)"` in `~/.bashrc`
- **zsh** — `eval "$(jdkfind init zsh)"` in `~/.zshrc`
- **fish** — `jdkfind init fish | source` in `config.fish`; or drop the
  wrapper into `~/.config/fish/functions/jdkfind.fish` (packagers:
  `/usr/share/fish/vendor_functions.d/`)
- **PowerShell** — `jdkfind init powershell | Invoke-Expression` in `$PROFILE`

The environment applies to the current shell only. `cmd.exe` has no functions,
so use run mode (`jdkfind 21 -- java -version`) or `--format powershell`; raw
`--format` also accepts `sh` (default) and `fish`.

## JSON output

`--json` is a stable machine-readable contract: camelCase keys, UTF-8, every
key always present, additive-only within a major version.

| Key                              | Type           | Meaning                                                                 |
|----------------------------------|----------------|-------------------------------------------------------------------------|
| `home`                           | string         | Installation home directory                                             |
| `version`                        | string         | Raw release `JAVA_VERSION`, falling back to the probed `java.version`   |
| `languageVersion`                | number \| null | Feature version (e.g. `21`)                                             |
| `hasCompiler`                    | boolean        | Ships `javac`                                                           |
| `prerelease`                     | boolean        | Pre-release build (`25-ea`, `24.0.1-ea+5`)                              |
| `vendor`                         | string         | Normalized upstream vendor (e.g. `Azul`)                                |
| `distribution`                   | string         | foojay-style distribution name (e.g. `Zulu`)                            |
| `vendorRaw`                      | string         | The binary's reported vendor, falling back to the release `IMPLEMENTOR` (empty when unknown) |
| `runtimeName` / `runtimeVersion` | string \| null | Probed, falling back to the release file (null when unknown)             |
| `vmName` / `vmVersion`           | string         | Probed, falling back to the release file (empty when unknown)           |
| `architecture` / `osName`        | string         | Probed, falling back to the release file (empty when unknown)           |
| `providers`                      | string[]       | Detection sources that reported this home                               |

`Jvm`, `JavaExecutable`, and the flattened `JvmInfo` can be serialized with
`System.Text.Json`.

Exit codes: `0` found, `1` none found, `2` usage error, `130` cancelled;
run mode (`--`) adds `126`/`127` when the command cannot be executed or is
missing. Ctrl+C (SIGINT) / SIGTERM cancel the scan — running probes are
killed — and exit with `130`.

## Library usage

```csharp
using JdkFind;

// Every locate is a fresh scan; the result merges every source that reported
// the same home.
foreach (var jvm in JdkFinder.Default.Locate())
    Console.WriteLine($"{jvm.LanguageVersion} {jvm.Vendor} -> {jvm.Home.FullName}");

// Customize with a with expression; the async overload takes a cancellation
// token for probes and release reads.
var finder = JdkFinder.Default with { Providers = [new NasSource()], ProbeRuntimeProperties = false };
IReadOnlyList<Jvm> jvms = await finder.LocateAsync(cancellationToken);

// Locate java executables directly: every installation's own java plus java
// binaries found in the configured directories. Home is null when no installation
// is recognized.
foreach (var java in JdkFinder.Default.LocateExecutables())
    Console.WriteLine($"{java.Version} -> {java.Path} (home: {java.Home?.FullName ?? "none"})");

// Default scans PATH; custom finders opt in explicitly. ProbeRuntimeProperties
// only affects home-backed entries — standalone candidates are always probed.
var executableFinder = JdkFinder.Default with { ExecutableDirectories = ["/opt/custom/bin"] };
IReadOnlyList<JavaExecutable> executables = await executableFinder.LocateExecutablesAsync(cancellationToken);
```

## Watching for changes

`JvmMonitor` is a long-running view of the machine's JVMs, shared by any number
of subscribers. It scans once on start and rescans on the poll interval, when a
watched directory reports a change, on `RequestRefresh()` and when the finder is
replaced. Every `WatchAsync` stream receives the current state first and then one
update per scan: the complete snapshot plus what was added, removed or changed
since the previous update *that stream* received. A subscriber that falls behind
gets fewer, later updates rather than a growing queue.

```csharp
await using var monitor = new JvmMonitor(
    JdkFinder.Default,
    new JvmMonitorOptions { PollInterval = TimeSpan.FromSeconds(30) });

// A finder reads JAVA_HOME and PATH when its providers are built; a caller that
// owns the environment knows when it changed and hands over a fresh one:
monitor.UpdateFinder(reconfiguredFinder);
monitor.RequestRefresh();

await foreach (var update in monitor.WatchAsync(cancellationToken))
{
    foreach (var jvm in update.Added)
        Console.WriteLine($"added: {jvm}");
    // update.Snapshot is the complete current state.
}
```

Disposing the monitor ends every stream gracefully; `monitor.Current` keeps the
last snapshot. A scan that throws — a custom `IJvmProvider` misbehaving — is
reported through `ScanFailed` and `LastError` and does not end monitoring.

Three things keep a scan cheap and its results stable:

- **Only what changed is probed.** A scan walks the directories and reads the
  release files; the runtime probe (one `java` process per installation) runs
  only for installations that appeared, changed or failed to probe last time.
  Unchanged installations keep the same `Jvm` instance across updates, so
  reference equality tells "unchanged" without comparing metadata.
- **The right directories are watched.** For each installation the monitor
  watches, without recursion, the directory installations are placed in (the
  parent of the installation root — bundle and keg suffixes stripped, so
  siblings land there) and the home's own top level, where the release file
  lives. Installs, removals, version switches and release-file rewrites are
  noticed without waiting for the poll, at one watch per directory regardless
  of installation size. Polling remains the correctness baseline.
- **Scans wait for the file system to settle.** A package manager writes an
  installation in bursts; the monitor waits until events have been quiet for
  `SettleInterval` before scanning, restarting the window on every event, so a
  burst produces one scan and the probe never meets a half-written home.

### Data binding

`JvmObservableMonitor` is one subscriber that maintains the current
installations in the `INotifyPropertyChanged`/`ObservableCollection` model used
by XAML, WinForms and MAUI. `Jvms` is a read-only observable collection kept in
scan order through `Add`, `Remove`, `Replace` and `Move` actions, so item
templates refresh without making `Jvm` mutable and a selected item stays in
place; `Count`, `IsRunning`, `LastUpdate`, `LastUpdated` and `LastError` raise
property changes. A failed scan surfaces through `LastError` while the
collection keeps its last good state.

```csharp
var state = JvmObservableMonitor.Start(monitor); // captures the UI SynchronizationContext

// Bind an items control to state.Jvms and labels to the properties above.
await state.DisposeAsync(); // the adapter does not own the monitor
```

`Start` captures `SynchronizationContext.Current`; call it on the UI thread (or
pass the UI context explicitly) so notifications arrive on the thread bindings
expect. With no context at all, updates are applied on the monitoring thread.

## Discovery sources

- **All platforms** — `JAVA_HOME`, `PATH` entries.
- **macOS** — `/System/Library/Java/JavaVirtualMachines`,
  `/Library/Java/JavaVirtualMachines`, `~/Library/Java/JavaVirtualMachines`,
  MacPorts (`/opt/local/share/java`), Homebrew kegs.
- **Linux** — `/usr/lib/jvm`, `/usr/java`, `/usr/lib64/jvm`, `/usr/lib32/jvm`,
  `/opt/jdk`, `/opt/jdks`, `/opt/ibm`, Gentoo layouts, `$SNAP` mirrors,
  Homebrew kegs; inside a flatpak sandbox the shared runtime extensions and
  `/app/jdk`; inside snap mounts `usr/lib/jvm` and the JetBrains `jbr`.
- **FreeBSD / OpenBSD** — `/usr/local` ports layout (`openjdk*`).
- **Nix** — `<profile>/lib/openjdk` under `NIX_PROFILES`, `~/.nix-profile`,
  `~/.local/state/nix/profiles`, `/nix/var/nix/profiles/default`,
  `/etc/profiles/per-user/*`, `/run/current-system/sw`.
- **Windows** — vendor directories under `%ProgramFiles%` /
  `%ProgramFiles(x86)%`, the JavaSoft/Adoptium/Microsoft/Azul/Corretto/
  AdoptOpenJDK/IBM Semeru/BellSoft registry keys (64- and 32-bit views),
  `%LOCALAPPDATA%\Programs`.
- **IDEs** — `~/.jdks` (IntelliJ) on Windows and Linux.
- **Version managers** — SDKMAN!, asdf, mise, jenv, Gradle, Jabba, Coursier,
  conda and Scoop, each honouring its environment variable (`SDKMAN_DIR`,
  `ASDF_DATA_DIR`, `MISE_DATA_DIR`, `JENV_ROOT`, `GRADLE_USER_HOME`,
  `JABBA_HOME`, `COURSIER_JVM_CACHE`/`COURSIER_CACHE`, `CONDA_PREFIX`,
  `SCOOP`/`SCOOP_GLOBAL`).

Environment variables win over defaults; missing or unreadable locations are
skipped silently; results are deduplicated by canonical path (symlinks
expanded), and `Providers` lists every source that reported the home.

`LocateExecutables` additionally checks every `ExecutableDirectories` entry
(`PATH` in `Default`) for a `java` binary. A binary with no recognized home is
reported with `Executable.Home == null`; one that resolves to a home carries it.
Standalone candidates are always probed, even when `ProbeRuntimeProperties` is
false (unless executable-path dedup matches a home-backed result); a candidate
that cannot be identified as Java is omitted, while one whose release file
identifies it still appears with `StartFailure` when the probe fails.
Executable-path deduplication always applies, independently of
`DeduplicateHomes`.

## Probing a specific JVM

Discovery answers what exists; probing answers whether a given binary runs and
what it reports. `JavaExecutable` is the runnable binary; `Jvm` is an
installation directory whose `Executable` property carries its own java.

```csharp
JavaExecutable? runtime = JdkFinder.Default.FromExecutable(userConfiguredJavaPath);
// or: JdkFinder.Default.FromHome(javaHomeDirectory);  → Jvm?, with jvm.Executable
if (runtime is null)
{
    // Not identified as Java: the probe produced no java.version and no
    // release file backs the path. An unidentified binary that fails to
    // run also lands here — there is no evidence it is a Java runtime.
}
else if (runtime.StartFailure is { } failure)
{
    // Identified by a backing release file but did not run to completion:
    // spawn error, exit code or timeout, plus the output tail for display.
    // (Probe output implies success, so it never coexists with this.)
}
else
{
    // runtime.Version, runtime.Architecture, ... describe what the binary
    // reported; runtime.Installation derives the full Jvm.
}
```

The probe runs `-XshowSettings:properties -version` with a 15-second cap that
kills the child on overrun (the synchronous factories take a `timeout`
override; the async twins take a cancellation token). JVM-affecting variables
(`_JAVA_OPTIONS`, `JDK_JAVA_OPTIONS`, `JAVA_TOOL_OPTIONS`, the J9
`JAVA_OPTIONS`/`IBM_JAVA_OPTIONS`/`OPENJ9_JAVA_OPTIONS`, `CLASSPATH`,
`LD_PRELOAD`/`LD_LIBRARY_PATH` and `DYLD_*`) are stripped, so the verdict
describes the binary, not the shell — discovery probes strip the same
variables. The factories treat a non-zero exit as a start failure; the
home-backed discovery probe tolerates it, so a runtime that printed properties
and then exited non-zero still contributes them. On `JavaExecutable`,
binary-reported values win over the release file, which fills only the gaps;
the `Jvm` projection keeps the release file authoritative and fills its
missing identity values (version, vendor, distribution) from the probe.
`FromExecutable` requires a path (a bare `java` is rejected because the OS
would resolve it through `PATH`).

## Build and test

```bash
dotnet build JdkFind.slnx
dotnet test JdkFind.Tests/JdkFind.Tests.csproj
```

Requires the .NET 10 SDK (see `global.json`). Tests are
[xunit.v3](https://xunit.net/), run by `dotnet test` through
Microsoft.Testing.Platform.

## License

[Apache-2.0](LICENSE)
