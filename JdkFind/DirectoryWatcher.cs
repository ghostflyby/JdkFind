using System.Security;

namespace JdkFind;

/// <summary>
///     Reports changes under a set of directories. The monitor retargets the set
///     after every scan; a directory the monitor no longer lists, or one whose
///     watcher failed, is not reported again until it is listed anew.
/// </summary>
internal interface IDirectoryWatcher : IDisposable
{
    /// <summary>
    ///     Observes exactly <paramref name="directories" />, without recursion,
    ///     from now on. Directories already observed keep their watcher.
    /// </summary>
    void Watch(IReadOnlyList<string> directories);
}

/// <summary>
///     The platform <see cref="FileSystemWatcher" /> behind
///     <see cref="IDirectoryWatcher" />: one non-recursive watcher per directory,
///     so an installation's size never matters. A directory that cannot be watched
///     is skipped — polling covers it — and a watcher that failed, through an
///     overflowed event queue or a handle that died with its directory, is
///     recreated on the next pass.
/// </summary>
internal sealed class FileSystemDirectoryWatcher(Action onChange) : IDirectoryWatcher
{
    private readonly Dictionary<string, Watched> _watched = new(PathComparison.Comparer);

    public void Watch(IReadOnlyList<string> directories)
    {
        var wanted = new HashSet<string>(directories, PathComparison.Comparer);

        List<string>? dropped = null;
        foreach (var (path, watched) in _watched)
            if (!wanted.Contains(path) || watched.Failed)
                (dropped ??= []).Add(path);

        if (dropped is not null)
            foreach (var path in dropped)
            {
                _watched[path].Watcher.Dispose();
                _watched.Remove(path);
            }

        foreach (var path in wanted)
            if (!_watched.ContainsKey(path) && TryCreate(path) is { } watched)
                _watched[path] = watched;
    }

    public void Dispose()
    {
        foreach (var watched in _watched.Values)
            watched.Watcher.Dispose();
        _watched.Clear();
    }

    private Watched? TryCreate(string path)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            var watched = new Watched(watcher);
            watcher.Changed += OnFileSystemEvent;
            watcher.Created += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Renamed += OnFileSystemEvent;
            watcher.Error += (_, _) =>
            {
                watched.Failed = true;
                onChange();
            };
            watcher.EnableRaisingEvents = true;
            return watched;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or SecurityException or NotSupportedException)
        {
            // Missing, unreadable or otherwise unwatchable: polling covers it.
            watcher?.Dispose();
            return null;
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e) => onChange();

    private sealed class Watched(FileSystemWatcher watcher)
    {
        internal FileSystemWatcher Watcher { get; } = watcher;

        internal volatile bool Failed;
    }
}
