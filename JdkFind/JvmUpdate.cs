namespace JdkFind;

/// <summary>
///     One monitor scan as one subscriber receives it: the complete current state
///     plus the changes relative to the previous update delivered to that
///     subscriber.
/// </summary>
public sealed record JvmUpdate
{
    /// <summary>The complete set of JVMs visible at scan time, in discovery order.
    /// The monitor identifies an installation by its physical directory, so entries
    /// that resolve to the same directory collapse to the first reported one even
    /// when <see cref="JdkFinder.DeduplicateHomes" /> is disabled. An installation
    /// that did not change keeps the same <see cref="Jvm" /> instance across
    /// updates.</summary>
    public required IReadOnlyList<Jvm> Snapshot { get; init; }

    /// <summary>Installations that appeared since the previous update.</summary>
    public required IReadOnlyList<Jvm> Added { get; init; }

    /// <summary>Installations that disappeared since the previous update.</summary>
    public required IReadOnlyList<Jvm> Removed { get; init; }

    /// <summary>Installations whose metadata changed since the previous update.</summary>
    public required IReadOnlyList<JvmChange> Changed { get; init; }
}

/// <summary>An installation whose metadata changed between two monitor scans.</summary>
public sealed record JvmChange
{
    /// <summary>The installation as the previous update reported it.</summary>
    public required Jvm Previous { get; init; }

    /// <summary>The installation as the current update reports it.</summary>
    public required Jvm Current { get; init; }
}
