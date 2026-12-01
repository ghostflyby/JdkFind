namespace JdkFind;

/// <summary>
///     The monitor's identity model and diff. An installation is identified by
///     its canonical home — every symbolic link expanded — so a home reported
///     through a different link is the same installation, and two entries that
///     collapse to one physical directory are one installation even when
///     <see cref="JdkFinder.DeduplicateHomes" /> is off (the first reported wins).
/// </summary>
internal static class JvmDiff
{
    internal static string IdentityOf(Jvm jvm) => JdkFinder.GetDeduplicationKey(jvm.Home.FullName);

    /// <summary>Diffs two snapshots by identity. The first snapshot against an
    /// empty one reports every installation as added.</summary>
    internal static JvmUpdate Compute(IReadOnlyList<Jvm> previous, IReadOnlyList<Jvm> current)
    {
        var previousByKey = new Dictionary<string, Jvm>(PathComparison.Comparer);
        foreach (var jvm in previous)
            previousByKey.TryAdd(IdentityOf(jvm), jvm);

        var currentKeys = new HashSet<string>(PathComparison.Comparer);
        var unique = new List<Jvm>(current.Count);
        var added = new List<Jvm>();
        var changed = new List<JvmChange>();

        foreach (var jvm in current)
        {
            var key = IdentityOf(jvm);
            if (!currentKeys.Add(key))
                continue;

            unique.Add(jvm);
            if (!previousByKey.TryGetValue(key, out var before))
                added.Add(jvm);
            else if (!ReferenceEquals(before, jvm) && !before.Equals(jvm))
                changed.Add(new JvmChange { Previous = before, Current = jvm });
        }

        var removedKeys = new HashSet<string>(PathComparison.Comparer);
        var removed = new List<Jvm>();
        foreach (var jvm in previous)
        {
            var key = IdentityOf(jvm);
            if (!currentKeys.Contains(key) && removedKeys.Add(key))
                removed.Add(jvm);
        }

        return new JvmUpdate
        {
            Snapshot = unique.AsReadOnly(),
            Added = added,
            Removed = removed,
            Changed = changed,
        };
    }
}
