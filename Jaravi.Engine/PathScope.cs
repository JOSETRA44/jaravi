namespace Jaravi.Engine;

/// <summary>
/// The single answer to "is this path the root or inside it?", shared by the
/// Scope Gate and by the CLI when it picks which running instance owns a
/// directory. Two hand-written copies of this check used to exist and both made
/// the same two mistakes, which is why it lives in one place now:
/// <list type="bullet">
/// <item>They always ignored case. That is right for Windows and the default
/// macOS file system, but on Linux "/work/Repo" and "/work/repo" are two
/// unrelated directories, and an allowed root of one opened the other.</item>
/// <item>They appended a separator to the normalized root. A file-system root
/// ("/", "C:\") already ends in one, so "//" or "C:\\" matched nothing.</item>
/// </list>
/// </summary>
public static class PathScope
{
    /// <summary>
    /// How the platform's default file system compares names. A case-sensitive
    /// APFS volume on macOS would be compared too loosely; that setup is rare and
    /// the alternative (exact case on macOS) would reject the paths users type.
    /// </summary>
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>Full path without a trailing separator, except for a file-system root.</summary>
    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> or lies below
    /// it, segment-aware ("app" is not an ancestor of "application"). Both
    /// arguments are normalized first, so "..", "." and trailing separators do
    /// not change the answer.
    /// </summary>
    /// <exception cref="ArgumentException">A path that is not a valid path on this OS.</exception>
    public static bool IsSameOrUnder(string root, string path)
    {
        var fullRoot = Normalize(root);
        var fullPath = Normalize(path);

        if (fullPath.Equals(fullRoot, Comparison)) return true;

        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, Comparison);
    }
}
