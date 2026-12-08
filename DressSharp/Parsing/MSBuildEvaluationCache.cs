using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DressSharp.Parsing;

/// <summary>
/// Remembers MSBuild evaluations between runs, in one entry for each project and configuration that
/// is kept until a file that can change the answer is touched.
/// </summary>
/// <remarks>
/// Evaluating a project means loading MSBuild and reading the SDK's targets, which for a single
/// file costs more than reading, parsing and formatting it, and across a repository adds up to as
/// long as formatting every file. The inputs almost never change between runs, so a project's
/// evaluations are recorded with a fingerprint of them and reused until one of them is touched. A
/// changed fingerprint replaces the project's entry rather than adding another, and entries that
/// runs no longer use are swept away, so the cache stays the size of the projects in use.
/// </remarks>
sealed class MSBuildEvaluationCache(IMSBuildEvaluator inner, string? directory, string? legacyDirectory) : IMSBuildEvaluator, IDisposable
{
    const string DisableEnvironmentVariable = "DRESSSHARP_NO_MSBUILD_CACHE";
    const char Separator = '|';

    /// <summary>
    /// Files anywhere above the project that MSBuild imports implicitly. A change to any of them can
    /// change the evaluated properties or compile items.
    /// </summary>
    static readonly string[] DirectoryScopedInputs =
        [
            "Directory.Build.props",
            "Directory.Build.targets",
            "Directory.Packages.props",
            "global.json",
            "nuget.config",
            "NuGet.config",
        ];

    static readonly Lazy<string?> SdkFolder = new(FindSdkFolder);

    readonly ConcurrentDictionary<string, Lazy<Slot?>> _slots = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> _scopedInputStamps = new(FilePaths.Comparer);
    readonly FileAppSharing _fileApps = new();

    /// <summary>The cache kept for this user, unless there is nowhere to keep it or it is turned off.</summary>
    internal static MSBuildEvaluationCache ForUser(IMSBuildEvaluator inner)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DressSharp");
        return Path.IsPathFullyQualified(root) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DisableEnvironmentVariable))
            ? new(inner, Path.Combine(root, "evaluations"), Path.Combine(root, "msbuild"))
            : new(inner, null, null);
    }

    /// <summary>The sweep this cache started when it was disposed, if one was due.</summary>
    internal Task? Sweeping { get; private set; }

    public async ValueTask<MSBuildEvaluation> EvaluateAsync(
        string target,
        string configuration,
        string? targetFramework,
        MSBuildEvaluationKind kind,
        CancellationToken cancellationToken)
    {
        var slot = SlotFor(target, configuration);
        if (slot?.Find(targetFramework, kind, target) is { } remembered)
            return remembered;

        var evaluation = await inner.EvaluateAsync(target, configuration, targetFramework, kind, cancellationToken);

        // A failed evaluation usually means something the user is about to fix, so it is not worth
        // remembering, and remembering it would hide the fix until an input file happened to change.
        if (evaluation.Succeeded)
            slot?.Add(targetFramework, kind, evaluation);
        return evaluation;
    }

    /// <summary>
    /// Settles what a project's entry knows of <paramref name="leftOut"/>, files beneath the project's
    /// folder that it doesn't compile. The SDK finds a project's files by searching its folder, so a
    /// file added there can change what the project compiles without touching any input.
    /// </summary>
    /// <returns>
    /// Whether the entry is one an earlier run made without seeing one of the files, which may have
    /// been added since, so that the project needs evaluating again. An entry made in this run
    /// records the files instead, so that later runs don't take them for additions.
    /// </returns>
    internal bool Reconcile(string project, string configuration, IEnumerable<string> leftOut) =>
        _slots.TryGetValue(Key(Path.GetFullPath(project), configuration, ""), out var slot)
        && slot.IsValueCreated
        && slot.Value?.Reconcile(leftOut) == true;

    public void Dispose()
    {
        if (directory is not null && MSBuildEvaluationCacheSweep.IsDue(directory))
        {
            Sweeping = Task.Factory.StartNew(
                () => MSBuildEvaluationCacheSweep.Run(directory, legacyDirectory),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        (inner as IDisposable)?.Dispose();
    }

    Slot? SlotFor(string target, string configuration)
    {
        if (directory is null)
            return null;

        var fullPath = Path.GetFullPath(target);
        var isFileApp = IMSBuildEvaluator.IsFileApp(fullPath);
        var directives = isFileApp ? FileAppSharing.Directives(fullPath) : "";
        var owner = isFileApp ? _fileApps.Owner(fullPath) : fullPath;
        return directives is null
            ? null
            : _slots.GetOrAdd(
                Key(owner, configuration, owner == fullPath ? "" : directives),
                key => new(() => Load(directory, key, fullPath, owner, configuration, directives)))
                .Value;
    }

    /// <summary>
    /// The name of an entry: the project's, or for a file with no project, its own or the one it
    /// shares with the files in its folder that have the same directives.
    /// </summary>
    static string Key(string owner, string configuration, string sharedDirectives) =>
        Hash(string.Join(Separator, FilePaths.Canonical(owner), configuration, sharedDirectives));

    Slot? Load(string directory, string key, string fullPath, string owner, string configuration, string directives)
    {
        var inputs = Fingerprint(fullPath, directives);
        if (inputs is null)
            return null;

        var path = Path.Combine(directory, $"{key}.json");
        var projectFolder = IMSBuildEvaluator.IsFileApp(fullPath) ? null : Path.GetDirectoryName(fullPath)!;
        var remembered = Read(path) is { } entry
            && FilePaths.Comparer.Equals(entry.Owner, owner)
            && entry.Configuration == configuration
            && entry.Inputs == inputs
            && IsWhole(entry, projectFolder is null)
                ? entry
                : null;
        if (remembered is not null)
            KeepInUse(path);
        return new(path, projectFolder, remembered ?? new(owner, configuration, inputs, [], [], []), remembered is not null);
    }

    /// <summary>A fingerprint of the files an evaluation reads, or null when they can't be read.</summary>
    /// <remarks>
    /// A file with no project is built by the newest SDK that <c>dotnet</c> can find, unless a
    /// global.json picks another, so the folder of SDKs stands in for the SDK it would use.
    /// </remarks>
    string? Fingerprint(string fullPath, string directives)
    {
        try
        {
            var folder = Path.GetDirectoryName(fullPath)!;
            var ownInputs = IMSBuildEvaluator.IsFileApp(fullPath)
                ? $"{Separator}{directives}{Separator}{(SdkFolder.Value is { } sdkFolder ? Directory.GetLastWriteTimeUtc(sdkFolder).Ticks : -1)}"
                : Stamps([fullPath, .. RestoreOutputs(folder)]);
            return Hash($"{typeof(MSBuildEvaluationCache).Assembly.GetName().Version}{ownInputs}{ScopedInputStamps(folder)}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // What can't be read can't be watched for changes, so the evaluation isn't remembered.
            return null;
        }
    }

    /// <summary>The stamps of the files in and above a folder that MSBuild imports implicitly, read once a run.</summary>
    string ScopedInputStamps(string? folder) =>
        folder is null
            ? ""
            : _scopedInputStamps.GetOrAdd(
                folder,
                _ => Stamps(DirectoryScopedInputs.Select(fileName => Path.Combine(folder, fileName))) + ScopedInputStamps(Path.GetDirectoryName(folder)));

    /// <summary>Restore writes the package graph into obj, and that graph feeds evaluated properties.</summary>
    static IEnumerable<string> RestoreOutputs(string projectFolder)
    {
        var objFolder = Path.Combine(projectFolder, "obj");
        return Directory.Exists(objFolder)
            ? [.. Directory.EnumerateFiles(objFolder, "*.nuget.g.*").Order(StringComparer.Ordinal), Path.Combine(objFolder, "project.assets.json")]
            : [];
    }

    /// <remarks>
    /// Spelled the same however the path was, so that a path spelled two ways, as editors do with a
    /// drive letter, doesn't make each spelling replace the other's entry.
    /// </remarks>
    static string Stamps(IEnumerable<string> inputs) =>
        string.Concat(inputs.Select(input => new FileInfo(input) is var info && info.Exists
            ? $"{Separator}{FilePaths.Canonical(input)}{Separator}{info.LastWriteTimeUtc.Ticks}{Separator}{info.Length}"
            : $"{Separator}{FilePaths.Canonical(input)}{Separator}-1"));

    /// <summary>
    /// The folder of SDKs beside the <c>dotnet</c> on the path, the one that builds files with no
    /// project. Installing or removing an SDK changes it.
    /// </summary>
    static string? FindSdkFolder()
    {
        try
        {
            return (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(folder => new FileInfo(Path.Combine(folder, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
                .Where(muxer => muxer.Exists)
                .Select(muxer => Path.Combine(Path.GetDirectoryName(muxer.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? muxer.FullName)!, "sdk"))
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    static Entry? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), MSBuildEvaluationCacheJson.Default.Entry) : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether an entry that was read back holds every answer a run asks of it, each pointing at files
    /// it has. Only such entries are written, so any other was damaged or written by something else.
    /// </summary>
    static bool IsWhole(Entry entry, bool isFileApp) =>
        entry is { FileLists: { } fileLists, LeftOut: { } leftOut, Answers: { } answers }
        && fileLists.All(files => files is not null && files.All(file => file is not null))
        && leftOut.All(file => file is not null)
        && answers.All(answer => answer is { Properties: not null }
            && (isFileApp ? answer.FileList == -1 : answer.FileList >= 0 && answer.FileList < fileLists.Length))
        && IsComplete(answers, isFileApp);

    /// <summary>
    /// Whether the answers are all that a run asks: a file's compilation, or a project's declaration
    /// and the compilation of each framework it declares.
    /// </summary>
    static bool IsComplete(IReadOnlyCollection<Answer> answers, bool isFileApp) =>
        isFileApp
            ? answers.Any(answer => answer is { Framework: null, Kind: MSBuildEvaluationKind.Compilation })
            : answers.FirstOrDefault(answer => answer is { Framework: null, Kind: MSBuildEvaluationKind.Declaration }) is { } declaration
                && MSBuildEvaluation.Frameworks(declaration.Properties).All(framework =>
                    answers.Any(answer => answer.Kind == MSBuildEvaluationKind.Compilation && answer.Framework == framework));

    static void Write(string path, Entry entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Concurrent runs may race on the same entry, so publish it by rename rather than
            // letting a reader see a half-written file.
            var stagingPath = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllBytes(stagingPath, JsonSerializer.SerializeToUtf8Bytes(entry, MSBuildEvaluationCacheJson.Default.Entry));
            File.Move(stagingPath, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A cache that can't be written is only a missed optimization.
        }
    }

    /// <summary>Marks an entry as in use, so the sweep keeps it, at most once a day.</summary>
    static void KeepInUse(string path)
    {
        try
        {
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - MSBuildEvaluationCacheSweep.Interval)
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unmarked, an entry in daily use is at worst swept, and evaluated again, once a month.
        }
    }

    static string Absolute(string projectFolder, string relativePath) =>
        Path.IsPathFullyQualified(relativePath) ? relativePath
            : relativePath.StartsWith("..", StringComparison.Ordinal) ? Path.GetFullPath(Path.Join(projectFolder, relativePath))
            : Path.Join(projectFolder, relativePath);

    /// <summary>What a project's evaluations were in one configuration, as of one fingerprint of their inputs.</summary>
    /// <param name="Owner">The project, or for files with no project, the file or the folder they share.</param>
    /// <param name="Inputs">A fingerprint of the files the evaluations depend on.</param>
    /// <param name="FileLists">
    /// Each distinct list of files the evaluations compile, relative to the project's folder. The
    /// declaration and every framework usually compile the same files, so they share one list.
    /// </param>
    /// <param name="LeftOut">
    /// Files beneath the project's folder that the project doesn't compile, relative to the folder, so
    /// that a later run can tell them from files added since.
    /// </param>
    internal sealed record Entry(string Owner, string Configuration, string Inputs, string[][] FileLists, string[] LeftOut, Answer[] Answers);

    /// <param name="FileList">
    /// The index in <see cref="Entry.FileLists"/> of the files the evaluation compiles, or -1 for a
    /// file with no project, which compiles only itself.
    /// </param>
    internal sealed record Answer(string? Framework, MSBuildEvaluationKind Kind, IReadOnlyDictionary<string, string> Properties, int FileList);

    /// <summary>The entry for one project and configuration, as it stands during this run.</summary>
    /// <remarks>
    /// An entry is written only once it holds every answer a run asks for, so that a remembered entry
    /// is what one run found rather than a mix of runs that may have seen different files, and as
    /// soon as it does, so that a run cut short keeps what it finished.
    /// </remarks>
    sealed class Slot(string path, string? projectFolder, Entry entry, bool remembered)
    {
        readonly Lock _lock = new();
        readonly Dictionary<int, string[]> _absoluteFileLists = [];
        Entry _entry = entry;
        bool _remembered = remembered;
        HashSet<string>? _leftOut;

        bool IsFileApp => projectFolder is null;

        internal MSBuildEvaluation? Find(string? targetFramework, MSBuildEvaluationKind kind, string target)
        {
            lock (_lock)
            {
                var answer = _entry.Answers.FirstOrDefault(answer => answer.Kind == kind && answer.Framework == targetFramework);
                return answer is null ? null : new MSBuildEvaluation(true, answer.Properties, CompileItems(answer, target), "");
            }
        }

        internal void Add(string? targetFramework, MSBuildEvaluationKind kind, MSBuildEvaluation evaluation)
        {
            lock (_lock)
            {
                var (fileLists, fileList) = IsFileApp
                    ? (_entry.FileLists, -1)
                    : Including(_entry.FileLists, [.. evaluation.CompileItems.Select(Relative)]);
                var answer = new Answer(targetFramework, kind, new Dictionary<string, string>(evaluation.Properties), fileList);
                _entry = _entry with
                    {
                        FileLists = fileLists,
                        Answers = [.. _entry.Answers.Where(existing => existing.Kind != kind || existing.Framework != targetFramework), answer],
                    };
                SaveIfComplete();
            }
        }

        /// <inheritdoc cref="MSBuildEvaluationCache.Reconcile"/>
        internal bool Reconcile(IEnumerable<string> leftOut)
        {
            lock (_lock)
            {
                _leftOut ??= new(_entry.LeftOut.Select(file => Absolute(projectFolder!, file)), FilePaths.Comparer);
                var unseen = leftOut.Where(file => !_leftOut.Contains(file)).ToArray();
                var outdated = _remembered && unseen.Length > 0;
                if (outdated)
                {
                    // Deleted too, so that if evaluating again fails, a later run doesn't find it.
                    Reset();
                    MSBuildEvaluationCacheSweep.TryDelete(path);
                }
                else if (unseen.Length > 0)
                {
                    _leftOut.UnionWith(unseen);
                    _entry = _entry with { LeftOut = [.. _entry.LeftOut, .. unseen.Select(Relative)] };
                    SaveIfComplete();
                }

                return outdated;
            }
        }

        /// <remarks>
        /// The files left out are kept: the inputs are unchanged, so a file an earlier evaluation left
        /// out still is, and forgetting it would evaluate the project again whenever it's next seen.
        /// </remarks>
        void Reset()
        {
            _entry = _entry with { FileLists = [], Answers = [] };
            _absoluteFileLists.Clear();
            _remembered = false;
        }

        void SaveIfComplete()
        {
            if (IsComplete(_entry.Answers, IsFileApp))
                Write(path, _entry);
        }

        IReadOnlyList<string> CompileItems(Answer answer, string target)
        {
            if (answer.FileList < 0)
                return [target];

            if (!_absoluteFileLists.TryGetValue(answer.FileList, out var files))
            {
                files = [.. _entry.FileLists[answer.FileList].Select(file => Absolute(projectFolder!, file))];
                _absoluteFileLists[answer.FileList] = files;
            }

            return files;
        }

        /// <summary>
        /// A file relative to the project's folder, which keeps entries small, unless reading it back
        /// would spell it differently.
        /// </summary>
        string Relative(string file) =>
            Path.GetRelativePath(projectFolder!, file) is var relative && Absolute(projectFolder!, relative) == file ? relative : file;

        static (string[][] FileLists, int FileList) Including(string[][] fileLists, string[] files) =>
            Array.FindIndex(fileLists, existing => existing.SequenceEqual(files)) is var index and >= 0
                ? (fileLists, index)
                : ([.. fileLists, files], fileLists.Length);
    }
}

/// <remarks>Generated, so that reading an entry doesn't first build a serializer by reflection.</remarks>
[JsonSerializable(typeof(MSBuildEvaluationCache.Entry))]
partial class MSBuildEvaluationCacheJson : JsonSerializerContext;
