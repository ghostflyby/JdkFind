# AGENTS.md

Guidance for coding agents working in this repository.

## What this is

JdkFind locates installed JDKs on Windows, macOS and Linux. It ships as:

- `JdkFind/` — the library (net10.0, zero third-party dependencies)
- `JdkFind.Cli/` — the `jdkfind` dotnet tool (`PackAsTool`, portable package)
- `JdkFind.Tests/` — xunit.v3 tests (Exe + Microsoft.Testing.Platform)

All project directories live at the repository root; there is no `src/` nesting.

## Commands

```bash
 dotnet build JdkFind.slnx
 dotnet test JdkFind.Tests/JdkFind.Tests.csproj          # MTP mode via global.json
 dotnet pack JdkFind/JdkFind.csproj -c Release           # library package
 dotnet pack JdkFind.Cli/JdkFind.Cli.csproj -c Release   # tool package (command: jdkfind)
```

`global.json` pins the SDK floor (10.0.100, `latestFeature`) and sets
`test.runner = Microsoft.Testing.Platform`. Do not remove the MTP setting: the
legacy VSTest mode on the .NET 10 SDK refuses the xunit.v3 project.

## Hard requirements

- **AOT compatibility.** Both assemblies carry `IsAotCompatible`. No
  reflection-based discovery: providers are assembled as an explicit list
  behind `JdkFinder.Default`. JSON serialization is source-generated; do not
  add reflection-based serialization.
- **Environment variables win.** Version-manager providers read their env vars
  before falling back to default locations: `JAVA_HOME`, `GRADLE_USER_HOME`,
  `JABBA_HOME`, `SDKMAN_CANDIDATES_DIR`/`SDKMAN_DIR`, `SCOOP`/`SCOOP_GLOBAL`,
  `HOMEBREW_PREFIX`.
- **Platform guards.** Windows-only code checks `OperatingSystem.IsWindows()`
  and is annotated `[SupportedOSPlatform("windows")]`. The registry provider
  reads both the 64-bit and 32-bit views.
- **Resilience.** Missing and unreadable locations are skipped silently; one
  bad directory must never abort the scan.

## Architecture rules

- Providers return **validated** home paths: the `IJvmProvider` contract
  requires every path to pass the public `JavaHomeLayout.Probe`, and the
  capability interfaces apply it by default through the `GetJavaHome` seam (which may resolve a subpath — macOS bundle / Homebrew keg layouts). The
  facade trusts the contract (no re-validation) and owns deduplication plus
  release-file parsing (internal `ReleaseFile`).
- Deduplication merges candidates by canonical path (every symlink expanded per
  segment; case-insensitive on Windows and macOS). `Jvm.Providers` lists every
  provider that reported the home, in provider order — enumeration therefore
  materializes all providers before yielding, it does not stream incrementally.
- Executable-level discovery projects every located home's `Jvm.Executable` and
  scans `ExecutableDirectories` (the `PATH` entries in `Default`) for standalone
  `java` binaries. Home-backed entries honor `ProbeRuntimeProperties`; standalone
  candidates are always probed, appear with `Home == null` when no home is
  recognized, and results are deduplicated by canonical executable path.
- Injection constructors take clean non-null roots; env-var lookups and null
  handling stay inside the parameterless constructors' default resolution.
- The facade exposes no selection helpers: callers filter and pick over the
  returned installations themselves. The CLI selects newest version first with
  compiler-carrying installations preferred (`1.8.0_402` style versions are
  handled).
- Discovery is synchronous by design: every source is local file-system or
  registry I/O measured in milliseconds, and the BCL has no async
  directory-enumeration API to make it real. A future genuinely-async provider
  should add a parallel async interface instead of converting this contract.
- Monitoring is a hot shared service, never a per-enumeration loop: `JvmMonitor`
  owns one scan loop, started lazily by `WatchAsync`/`StartAsync` and stopped by
  `DisposeAsync`, which ends every stream gracefully. Each subscriber is a
  capacity-1 channel that keeps only the newest snapshot and diffs it against
  the update that subscriber last received (`JvmDiff`, keyed by canonical home).
  Loop state lives on the monitor; keep it out of the enumerator.
- A scan is a directory walk with probing off; `JvmProbeCache` runs the runtime
  probe only for installations whose release-derived metadata changed or whose
  previous probe failed, and returns the cached instance otherwise so unchanged
  installations are reference-equal across updates. Never probe every scan.
- Watch directories derive from the snapshot (`JavaHomeLayout.GetWatchDirectories`:
  the installation's parent directory and the home's top level, non-recursive)
  behind the internal `IDirectoryWatcher`, so installs and removals are noticed
  without recursive watchers; polling stays the correctness baseline. Only
  watcher events count as settle activity — poll ticks and `RequestRefresh`
  pass through the window without restarting it — and requests arriving during a
  window are consumed by the scan that follows it.
- A scan failure never ends monitoring: it is recorded on `LastError`, raised
  through `ScanFailed` (handler exceptions are swallowed) and retried on the
  next trigger.
- Namespaces: the root carries the facade and core abstractions; built-in
  providers live in `JdkFind.Providers`; JSON converter plumbing lives in
  `JdkFind.Json`. No `.Models`/`.Helpers`-style namespaces; helpers are
  `internal`, exposed to tests via `InternalsVisibleTo`.

## Public API contract

`JdkFind` is guarded by Microsoft.CodeAnalysis.PublicApiAnalyzers with
`TreatWarningsAsErrors`: every public symbol must be claimed in
`JdkFind/PublicAPI.Shipped.txt` or `JdkFind/PublicAPI.Unshipped.txt`, or the
build fails (RS0016 unclaimed addition, RS0017 unclaimed removal). When adding
or changing public API, update `PublicAPI.Unshipped.txt` — mark removals with a
`*REMOVED*<symbol>` line — then run `dotnet build`: the analyzer prints the
exact symbol strings to claim. Never touch `PublicAPI.Shipped.txt` by hand;
at release time the publish workflow opens a housekeeping PR moving that
release's Unshipped entries into Shipped, so Shipped mirrors what nuget.org
actually has.

## Tests

- xunit.v3 only. No VSTest packages (`Microsoft.NET.Test.Sdk`,
  `xunit.runner.visualstudio`); the test project is an `Exe` and `dotnet test`
  drives it through MTP directly.
- `TreatWarningsAsErrors` is on, so xunit analyzers fail the build.
- Tests run in parallel across classes: only `JdkFinderTests` may mutate
  process environment variables, and other test classes must not use
  `JdkFinder.Default` (its built-in sources read `JAVA_HOME`/`PATH` at
  construction). Build finders with explicit `Providers` instead — every
  scanning provider has a constructor accepting an explicit root.
- Symlink and permission tests skip Windows (link creation needs privileges)
  and skip when running as root (chmod has no effect).
- Monitor tests are event-driven: settle windows go through a gate, file-system
  changes through the fake `IDirectoryWatcher`, and providers signal scan
  starts; only the file-system integration test depends on real events. A
  request issued during a settle window is consumed by the scan that follows —
  sequence on the provider's scan signal, not on a request, when a scan must be
  known to have published.

## Conventions

- **English only** for code comments, XML docs, commit messages, and all
  documentation.
- Commit messages: imperative mood, concise subject (e.g. `Add Scoop
  provider`).
- `main` is protected: direct pushes are rejected, so land every change on a
  feature branch and open a pull request; merge only with green CI. Tag pushes (`v*.*.*`, the publish trigger) are not branch pushes and remain direct.
  Workflows are allowed to create and approve pull requests — the publish
  workflow's Shipped housekeeping PR relies on that setting.
- Before handing off, `dotnet build JdkFind.slnx` and
  `dotnet test JdkFind.Tests/JdkFind.Tests.csproj` must pass with zero
  warnings.
