namespace JdkFind;

/// <summary>Lexical path equality for local directories and files; case-insensitive on Windows/macOS, symlinks are not resolved.</summary>
internal static class PathComparison
{
    /// <summary>The comparison behind <see cref="Comparer" />, for span-based checks.</summary>
    internal static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    internal static readonly StringComparer Comparer = StringComparer.FromComparison(Comparison);

    internal static bool DirectoryEquals(DirectoryInfo? left, DirectoryInfo? right) =>
        ReferenceEquals(left, right) ||
        (left is not null && right is not null && Comparer.Equals(left.FullName, right.FullName));

    internal static int DirectoryHash(DirectoryInfo? value) =>
        value is null ? 0 : Comparer.GetHashCode(value.FullName);

    internal static bool PathEquals(string? left, string? right) => Comparer.Equals(left, right);

    internal static int PathHash(string? value) => value is null ? 0 : Comparer.GetHashCode(value);
}
