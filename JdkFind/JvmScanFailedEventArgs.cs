namespace JdkFind;

/// <summary>Describes a monitor scan that failed.</summary>
public sealed class JvmScanFailedEventArgs : EventArgs
{
    /// <summary>Creates the event for the error that failed the scan.</summary>
    public JvmScanFailedEventArgs(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Exception = exception;
    }

    /// <summary>The error that failed the scan.</summary>
    public Exception Exception { get; }
}
