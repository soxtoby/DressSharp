using System.Collections.Concurrent;

namespace DressSharp.Parsing;

/// <summary>
/// Decides which files with no project can share an evaluation. MSBuild wraps each such file in a
/// project named after it and reads nothing else of the file but its <c>#:</c> directives, so the
/// files in one folder with the same directives evaluate alike, unless a build file imported into
/// those projects tells them apart by name.
/// </summary>
sealed class FileAppSharing
{
    /// <summary>The build files MSBuild imports into a project from the nearest folder above that has one.</summary>
    static readonly string[] ImportedBuildFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    /// <summary>
    /// What a build file mentions when it can tell files apart: a name MSBuild derives from the
    /// file's, or an import of another file that could mention one out of sight.
    /// </summary>
    static readonly string[] Distinctions =
        [
            "MSBuildProjectName",
            "MSBuildProjectFile",
            "MSBuildProjectFullPath",
            "AssemblyName",
            "RootNamespace",
            "TargetName",
            "<Import",
        ];

    readonly ConcurrentDictionary<string, bool> _distinguishingFolders = new(FilePaths.Comparer);
    readonly ConcurrentDictionary<string, bool> _distinguishingBuildFiles = new(FilePaths.Comparer);

    /// <summary>
    /// What a file's evaluation answers for: the folder the file is in, shared by the files there with
    /// the same directives, or the file alone when the build files above can tell them apart.
    /// </summary>
    internal string Owner(string fullPath)
    {
        var folder = Path.GetDirectoryName(fullPath)!;
        return _distinguishingFolders.GetOrAdd(folder, Distinguishes) ? fullPath : folder;
    }

    /// <summary>
    /// The <c>#:</c> lines of a file with no project, which MSBuild reads only ahead of the file's first
    /// token, or null when the file can't be read.
    /// </summary>
    internal static string? Directives(string file)
    {
        try
        {
            var directives = new List<string>();
            var inComment = false;
            using var lines = File.ReadLines(file).GetEnumerator();
            var inHeader = true;
            while (inHeader && lines.MoveNext())
            {
                var line = AfterComments(lines.Current, ref inComment);
                if (line.StartsWith("#:", StringComparison.Ordinal))
                    directives.Add(line.TrimEnd());
                inHeader = line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal);
            }

            return string.Join('\n', directives);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What a line holds after the block comments at its start, given whether one is already open.</summary>
    static string AfterComments(string line, ref bool inComment)
    {
        var rest = line.TrimStart();
        while (rest.Length > 0 && (inComment || rest.StartsWith("/*", StringComparison.Ordinal)))
        {
            var end = rest.IndexOf("*/", inComment ? 0 : 2, StringComparison.Ordinal);
            inComment = end < 0;
            rest = inComment ? "" : rest[(end + 2)..].TrimStart();
        }

        return rest;
    }

    bool Distinguishes(string folder) =>
        ImportedBuildFiles.Any(fileName => Nearest(folder, fileName) is { } buildFile
            && _distinguishingBuildFiles.GetOrAdd(buildFile, MentionsDistinction));

    static string? Nearest(string folder, string fileName)
    {
        var current = folder;
        while (current is not null && !File.Exists(Path.Combine(current, fileName)))
            current = Path.GetDirectoryName(current);
        return current is null ? null : Path.Combine(current, fileName);
    }

    /// <remarks>A build file that can't be read is taken to tell files apart, which costs only sharing.</remarks>
    static bool MentionsDistinction(string buildFile)
    {
        try
        {
            var text = File.ReadAllText(buildFile);
            return Distinctions.Any(distinction => text.Contains(distinction, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
