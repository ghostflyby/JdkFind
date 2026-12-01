namespace JdkFind;

/// <summary>
///     Options for <see cref="JvmMonitor" />.
/// </summary>
public sealed record JvmMonitorOptions
{
    /// <summary>
    ///     How often the monitor rescans the configured sources. Zero or negative
    ///     disables timed rescans; file-system events and
    ///     <see cref="JvmMonitor.RequestRefresh" /> still trigger scans.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Watch the directories installations live in so that installs, removals,
    ///     version switches and release-file rewrites are noticed without waiting
    ///     for the poll. Two directories are watched per installation, without
    ///     recursion: the directory installations are placed in (the parent of the
    ///     installation root, with bundle and keg suffixes stripped) and the home's
    ///     own top level, where the release file lives. Polling remains the
    ///     correctness baseline: a directory must already exist to be watched,
    ///     watch descriptors can run out, event queues can overflow, and a change
    ///     deeper inside an installation is not reported. Default is true.
    /// </summary>
    public bool WatchFileSystem { get; init; } = true;

    /// <summary>
    ///     How long file-system events must stay quiet before a scan starts. A
    ///     package manager writes an installation in bursts; probing it half-written
    ///     can run a broken java. The window restarts on every event, so a burst
    ///     produces one scan after it settles. Zero disables the quiet period.
    ///     Scans triggered by the poll or by <see cref="JvmMonitor.RequestRefresh" />
    ///     pass through the same window but do not restart it.
    /// </summary>
    public TimeSpan SettleInterval { get; init; } = TimeSpan.FromMilliseconds(500);
}
