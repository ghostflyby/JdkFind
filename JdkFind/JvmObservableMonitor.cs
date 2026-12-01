using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace JdkFind;

/// <summary>
///     A data-binding adapter over <see cref="JvmMonitor" />: one subscriber that
///     maintains the current installations in a
///     <see cref="ReadOnlyObservableCollection{T}" /> and raises
///     <see cref="PropertyChanged" /> for the state a view binds to.
///     Notifications are marshalled to the synchronization context captured by
///     <see cref="Start" /> — normally the UI thread's — so XAML, WinForms and
///     MAUI bindings observe them on the thread they expect. Each update
///     reconciles the collection with the snapshot in scan order through
///     <c>Add</c>, <c>Remove</c>, <c>Replace</c> and <c>Move</c> actions, so item
///     templates refresh without making <see cref="Jvm" /> mutable and an item
///     the user selected stays in place. A failed scan surfaces through
///     <see cref="LastError" /> while the collection keeps its last good state.
///     The adapter does not own the monitor; dispose both.
/// </summary>
public sealed class JvmObservableMonitor : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly JvmMonitor _monitor;
    private readonly SynchronizationContext? _synchronizationContext;
    private readonly ObservableCollection<Jvm> _jvms = [];
    private readonly List<string> _keys = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _completion;
    private int _disposed;

    private JvmObservableMonitor(JvmMonitor monitor, SynchronizationContext? synchronizationContext)
    {
        _monitor = monitor;
        _synchronizationContext = synchronizationContext;
        Jvms = new ReadOnlyObservableCollection<Jvm>(_jvms);
        _completion = Task.Run(RunAsync);
    }

    /// <summary>
    ///     Starts observing <paramref name="monitor" />. When
    ///     <paramref name="synchronizationContext" /> is null the current
    ///     context is captured; call this from the UI thread so notifications
    ///     arrive there, or pass that thread's context explicitly when starting
    ///     from a background thread. With no context at all, updates are
    ///     applied on the monitoring thread.
    /// </summary>
    public static JvmObservableMonitor Start(
        JvmMonitor monitor, SynchronizationContext? synchronizationContext = null)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return new JvmObservableMonitor(monitor, synchronizationContext ?? SynchronizationContext.Current);
    }

    /// <summary>The current installations, in scan order.</summary>
    public ReadOnlyObservableCollection<Jvm> Jvms { get; }

    /// <summary>The number of entries in <see cref="Jvms" />, updated after each applied update.</summary>
    public int Count
    {
        get;
        private set => SetProperty(ref field, value);
    }

    /// <summary>True while the adapter is subscribed: false after disposal, once
    /// the monitor was disposed, or after an update could not be applied.</summary>
    public bool IsRunning
    {
        get;
        private set => SetProperty(ref field, value);
    } = true;

    /// <summary>The last applied update, or null before the initial one.</summary>
    public JvmUpdate? LastUpdate
    {
        get;
        private set => SetProperty(ref field, value);
    }

    /// <summary>When the last update was applied, or null before the initial one.</summary>
    public DateTimeOffset? LastUpdated
    {
        get;
        private set => SetProperty(ref field, value);
    }

    /// <summary>The error that failed the most recent scan, cleared by the next
    /// successful update; or the error that stopped the adapter.</summary>
    public string? LastError
    {
        get;
        private set => SetProperty(ref field, value);
    }

    /// <summary>Completes when the adapter stops, whether by disposal or error.</summary>
    public Task Completion => _completion;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _completion.ConfigureAwait(false);
            _stop.Dispose();
            return;
        }

        await _completion.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        _monitor.ScanFailed += OnScanFailed;
        try
        {
            await foreach (var update in _monitor.WatchAsync(_stop.Token).ConfigureAwait(false))
            {
                // Canonical-path work is file-system I/O: it stays on the
                // monitoring thread, and the captured context only applies
                // collection mutations and property notifications.
                var keys = new string[update.Snapshot.Count];
                for (var index = 0; index < keys.Length; index++)
                    keys[index] = JvmDiff.IdentityOf(update.Snapshot[index]);

                await MarshalAsync(() => Apply(update, keys), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Disposal.
        }
        catch (Exception exception)
        {
            await ApplyBestEffortAsync(() => LastError = exception.Message).ConfigureAwait(false);
        }
        finally
        {
            _monitor.ScanFailed -= OnScanFailed;
            await ApplyBestEffortAsync(() => IsRunning = false).ConfigureAwait(false);
        }
    }

    private void OnScanFailed(object? sender, JvmScanFailedEventArgs e)
    {
        void SetError() => LastError = e.Exception.Message;

        // Fire-and-forget: a failure carries no collection state to apply in order.
        var context = _synchronizationContext;
        if (context is null || SynchronizationContext.Current == context)
            SetError();
        else
            context.Post(_ => SetError(), null);
    }

    /// <summary>Reconciles the collection with the update's snapshot. Removals
    /// go first, so that the collection holds only installations still present;
    /// the walk of the snapshot then makes each position agree with it by
    /// inserting a new installation, moving a misplaced one or replacing a
    /// changed instance.</summary>
    private void Apply(JvmUpdate update, IReadOnlyList<string> keys)
    {
        var snapshot = update.Snapshot;
        var present = new HashSet<string>(keys, PathComparison.Comparer);
        for (var index = _jvms.Count - 1; index >= 0; index--)
        {
            if (present.Contains(_keys[index]))
                continue;

            _jvms.RemoveAt(index);
            _keys.RemoveAt(index);
        }

        for (var index = 0; index < snapshot.Count; index++)
        {
            var existing = IndexOfKey(keys[index], index);
            if (existing < 0)
            {
                _jvms.Insert(index, snapshot[index]);
                _keys.Insert(index, keys[index]);
                continue;
            }

            if (existing != index)
            {
                _jvms.Move(existing, index);
                _keys.RemoveAt(existing);
                _keys.Insert(index, keys[index]);
            }

            if (!ReferenceEquals(_jvms[index], snapshot[index]))
                _jvms[index] = snapshot[index];
        }

        LastError = null;
        LastUpdate = update;
        LastUpdated = DateTimeOffset.UtcNow;
        Count = _jvms.Count;
    }

    private int IndexOfKey(string key, int start)
    {
        for (var index = start; index < _keys.Count; index++)
            if (PathComparison.Comparer.Equals(_keys[index], key))
                return index;

        return -1;
    }

    /// <summary>Runs <paramref name="action" /> on the captured context and
    /// completes after it has been applied, so updates stay ordered and a slow
    /// UI pauses the adapter instead of skipping updates. A posted action is
    /// dropped once the token is cancelled, so nothing is applied after
    /// disposal.</summary>
    private Task MarshalAsync(Action action, CancellationToken cancellationToken)
    {
        var context = _synchronizationContext;
        if (context is null || SynchronizationContext.Current == context)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }, null);

        return completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Terminal notifications must not keep <see cref="Completion" /> (and
    /// therefore <see cref="DisposeAsync" />) hostage when the synchronization
    /// context stopped pumping; fall back to an inline update after a bounded wait.</summary>
    private async Task ApplyBestEffortAsync(Action action)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await MarshalAsync(action, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            action();
        }
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
