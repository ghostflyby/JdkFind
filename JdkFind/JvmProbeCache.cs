namespace JdkFind;

/// <summary>
///     Remembers the probed installation behind each canonical home so a scan
///     re-probes only what changed: the runtime probe spawns one java process per
///     installation, far more work than the directory walk that finds them. An
///     installation is re-probed when its file-system-derived metadata differs
///     from the last pass — release file, layout, reporting path — or when its
///     previous probe failed, so a broken or half-written installation heals on
///     its own. Unchanged installations keep the published instance, which keeps
///     them reference-equal across snapshots.
/// </summary>
internal sealed class JvmProbeCache
{
    private Dictionary<string, Entry> _entries = new(PathComparison.Comparer);
    private bool _probeRuntime;

    /// <summary>
    ///     Turns the unprobed installations of a directory walk into the published
    ///     ones, probing only the new, the changed and the previously failed —
    ///     concurrently, as a full scan would. Homes that vanished between the
    ///     walk and their probe are dropped; duplicate homes keep the first
    ///     reported, which is the monitor's identity model.
    /// </summary>
    internal async Task<IReadOnlyList<Jvm>> ResolveAsync(
        IReadOnlyList<Jvm> scanned, JdkFinder finder, CancellationToken cancellationToken)
    {
        if (_probeRuntime != finder.ProbeRuntimeProperties)
        {
            // The cached instances were built under the other mode.
            _entries.Clear();
            _probeRuntime = finder.ProbeRuntimeProperties;
        }

        // Slot i of the plan is the installation published for the i-th distinct
        // home; null marks one that still needs its probe.
        var scannedDistinct = new List<Jvm>(scanned.Count);
        var plan = new Jvm?[scanned.Count];
        var pending = new List<int>();
        var seen = new HashSet<string>(PathComparison.Comparer);
        foreach (var jvm in scanned)
        {
            var key = JvmDiff.IdentityOf(jvm);
            if (!seen.Add(key))
                continue;

            scannedDistinct.Add(jvm);
            if (_entries.TryGetValue(key, out var entry) &&
                entry.Published.Executable.StartFailure is null &&
                HasSameMetadata(jvm, entry.Fingerprint))
            {
                // The providers do not influence a probe, but the published
                // instance must list the sources that report the home now.
                plan[scannedDistinct.Count - 1] = ProviderSequence.Equals(entry.Published.Providers, jvm.Providers)
                    ? entry.Published
                    : entry.Published with { Providers = jvm.Providers };
            }
            else
            {
                pending.Add(scannedDistinct.Count - 1);
            }
        }

        if (finder.ProbeRuntimeProperties)
        {
            // One java process per pending installation: run them concurrently,
            // bounded like the finder's own probing.
            await Parallel.ForEachAsync(
                    pending,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                        CancellationToken = cancellationToken,
                    },
                    async (slot, token) => plan[slot] = await finder
                        .LocateHomeAsync(scannedDistinct[slot].Home.FullName, scannedDistinct[slot].Providers, token)
                        .ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        else
        {
            foreach (var slot in pending)
                plan[slot] = scannedDistinct[slot];
        }

        var retained = new Dictionary<string, Entry>(PathComparison.Comparer);
        var resolved = new List<Jvm>(scannedDistinct.Count);
        for (var slot = 0; slot < scannedDistinct.Count; slot++)
        {
            // A home that vanished between the walk and its probe publishes nothing.
            if (plan[slot] is not { } published)
                continue;

            resolved.Add(published);
            retained[JvmDiff.IdentityOf(scannedDistinct[slot])] = new Entry(scannedDistinct[slot], published);
        }

        _entries = retained;
        return resolved.AsReadOnly();
    }

    /// <summary>Everything but the providers: the probe never depends on them.</summary>
    private static bool HasSameMetadata(Jvm scanned, Jvm fingerprint) =>
        (scanned with { Providers = fingerprint.Providers }).Equals(fingerprint);

    private sealed record Entry(Jvm Fingerprint, Jvm Published);
}
