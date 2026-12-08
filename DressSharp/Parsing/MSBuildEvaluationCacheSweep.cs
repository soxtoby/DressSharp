using System.Text.Json;

namespace DressSharp.Parsing;

/// <summary>Keeps the evaluation cache the size of what runs use, once a day.</summary>
static class MSBuildEvaluationCacheSweep
{
    const string MarkerFileName = "swept";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>How long a file is kept once no run is using it.</summary>
    static readonly TimeSpan UnusedLifetime = TimeSpan.FromDays(30);

    internal static bool IsDue(string directory) =>
        File.GetLastWriteTimeUtc(Path.Combine(directory, MarkerFileName)) < DateTime.UtcNow - Interval;

    /// <summary>
    /// Deletes the entries of projects and files that no longer exist or that no run has used for a
    /// month, staging files that a run left behind, and month-old files of the previous layout,
    /// <paramref name="legacyDirectory"/>. A sweep cut short by the process ending is taken up again
    /// by a later run, since only a finished one is marked.
    /// </summary>
    /// <remarks>
    /// The previous layout kept an entry for every change to a project's inputs. Versions from before
    /// this one still use it, and write an entry again when they find it gone, so its files go only
    /// once they are as old as an unused entry here.
    /// </remarks>
    internal static void Run(string directory, string? legacyDirectory)
    {
        var unusedBefore = DateTime.UtcNow - UnusedLifetime;
        foreach (var entryPath in FilesIn(directory, "*.json").Where(entryPath => IsStale(entryPath, unusedBefore)))
            TryDelete(entryPath);
        foreach (var stagingPath in FilesIn(directory, "*.tmp").Where(stagingPath => File.GetLastWriteTimeUtc(stagingPath) < DateTime.UtcNow - Interval))
            TryDelete(stagingPath);
        if (legacyDirectory is not null)
        {
            foreach (var legacyPath in FilesIn(legacyDirectory, "*").Where(legacyPath => File.GetLastWriteTimeUtc(legacyPath) < unusedBefore))
                TryDelete(legacyPath);
            TryDeleteEmptyDirectory(legacyDirectory);
        }
        TryMark(Path.Combine(directory, MarkerFileName));
    }

    /// <summary>
    /// Whether an entry can go: what it answers for is gone, no run has used it for a while, or it
    /// can't be parsed. One that can't be read just now is left for a later sweep.
    /// </summary>
    static bool IsStale(string entryPath, DateTime unusedBefore)
    {
        try
        {
            return File.GetLastWriteTimeUtc(entryPath) < unusedBefore
                || JsonSerializer.Deserialize(File.ReadAllBytes(entryPath), MSBuildEvaluationCacheJson.Default.Entry) is not { Owner: { } owner }
                || !Exists(owner);
        }
        catch (JsonException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static IEnumerable<string> FilesIn(string directory, string pattern)
    {
        try
        {
            return Directory.GetFiles(directory, pattern);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another run is using it; a later sweep will find it again.
        }
    }

    static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            Directory.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Already gone, or still holding files that are in use.
        }
    }

    static void TryMark(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unmarked, the sweep is simply due again on the next run.
        }
    }
}
