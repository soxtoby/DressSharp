namespace DressSharp.Parsing;

/// <summary>How paths compare on the file system this runs on.</summary>
static class FilePaths
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether <paramref name="path"/> is <paramref name="directory"/> or somewhere beneath it.</summary>
    internal static bool IsUnder(string path, string directory) =>
        Path.GetRelativePath(directory, path) is var relative
        && !Path.IsPathRooted(relative)
        && relative != ".."
        && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    /// <summary>The one spelling of a path that every spelling the file system treats as the same path shares.</summary>
    internal static string Canonical(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
}
