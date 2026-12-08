using System.Text.Json;
using DressSharp.Parsing;
using EasyAssertions;
using Xunit;
using Kind = DressSharp.Parsing.MSBuildEvaluationKind;

namespace DressSharp.UnitTests;

public sealed class MSBuildEvaluationCacheTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), $"DressSharp-{Guid.NewGuid():N}");
    readonly string cacheRoot = Path.Combine(Path.GetTempPath(), $"DressSharp-cache-{Guid.NewGuid():N}");
    readonly CountingEvaluator evaluator = new();

    public void Dispose()
    {
        foreach (var directory in new[] { root, cacheRoot }.Where(Directory.Exists))
            Directory.Delete(directory, true);
        GC.SuppressFinalize(this);
    }

    string CacheDirectory => Path.Combine(cacheRoot, "evaluations");

    string LegacyDirectory => Path.Combine(cacheRoot, "msbuild");

    [Fact]
    public async Task EvaluateAsync_in_a_later_run_answers_with_what_the_earlier_run_evaluated()
    {
        var project = File("App/App.csproj");
        string[] compileItems = [File("App/Program.cs"), Path.Combine(root, "Shared", "Linked.cs"), .. OnAnotherDrive("Elsewhere.cs")];
        evaluator.Answer = Success(compileItems, ("TargetFramework", "net10.0"), ("DefineConstants", "DEBUG;NET10_0"));
        await EvaluateInNewRun(project);
        var earlierRequests = evaluator.Requests.Count;

        var result = await EvaluateInNewRun(project);

        result.CompileItems.ShouldMatch(compileItems);
        result.Properties["DefineConstants"].ShouldBe("DEBUG;NET10_0");
        evaluator.Requests.Count.ShouldBe(earlierRequests);
    }

    [Fact]
    public async Task EvaluateAsync_in_a_later_run_answers_with_what_an_earlier_run_that_never_ended_evaluated()
    {
        var project = File("App/App.csproj");
        await Evaluate(new MSBuildEvaluationCache(evaluator, CacheDirectory, null), project);
        var earlierRequests = evaluator.Requests.Count;

        await EvaluateInNewRun(project);

        evaluator.Requests.Count.ShouldBe(earlierRequests);
    }

    [Fact]
    public async Task EvaluateAsync_after_a_run_that_stopped_before_compiling_each_framework_evaluates_the_project_again()
    {
        var project = File("App/App.csproj");
        var stopped = new MSBuildEvaluationCache(evaluator, CacheDirectory, null);
        await stopped.EvaluateAsync(project, "Debug", null, Kind.Declaration, TestContext.Current.CancellationToken);
        await EndRun(stopped);

        await EvaluateInNewRun(project);

        evaluator.Requests.ShouldMatch(
            [Request(project, null, Kind.Declaration), Request(project, null, Kind.Declaration), Request(project, "net10.0", Kind.Compilation)]);
    }

    [Fact]
    public async Task EvaluateAsync_after_the_project_file_changes_evaluates_again_in_place_of_the_earlier_entry()
    {
        var project = File("App/App.csproj");
        await EvaluateInNewRun(project);
        var earlierRequests = evaluator.Requests.Count;
        System.IO.File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        await EvaluateInNewRun(project);

        evaluator.Requests.Count.ShouldBe(2 * earlierRequests);
        Directory.GetFiles(CacheDirectory, "*.json").ShouldBeSingular();
    }

    [Fact]
    public async Task EvaluateAsync_with_a_damaged_entry_evaluates_again()
    {
        var project = File("App/App.csproj");
        string[] compileItems = [File("App/Program.cs")];
        evaluator.Answer = Success(compileItems, ("TargetFramework", "net10.0"));
        await EvaluateInNewRun(project);
        var earlierRequests = evaluator.Requests.Count;
        var entryPath = Directory.GetFiles(CacheDirectory, "*.json").Single();
        var entry = JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(entryPath), MSBuildEvaluationCacheJson.Default.Entry)!;
        var damaged = entry with { Answers = [.. entry.Answers.Select(answer => answer with { FileList = 7 })] };
        System.IO.File.WriteAllBytes(entryPath, JsonSerializer.SerializeToUtf8Bytes(damaged, MSBuildEvaluationCacheJson.Default.Entry));

        var result = await EvaluateInNewRun(project);

        result.CompileItems.ShouldMatch(compileItems);
        evaluator.Requests.Count.ShouldBe(2 * earlierRequests);
    }

    [Fact]
    public async Task EvaluateAsync_for_a_project_spelled_another_way_answers_from_the_same_entry()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Only Windows compares paths without regard to case.");
        var project = File("App/App.csproj");
        await EvaluateInNewRun(project);
        var earlierRequests = evaluator.Requests.Count;

        await EvaluateInNewRun(char.ToLowerInvariant(project[0]) + project[1..].ToUpperInvariant());
        await EvaluateInNewRun(project);

        evaluator.Requests.Count.ShouldBe(earlierRequests);
        Directory.GetFiles(CacheDirectory, "*.json").ShouldBeSingular();
    }

    [Fact]
    public async Task EvaluateAsync_for_files_with_no_project_and_the_same_directives_answers_each_from_one_evaluation()
    {
        var first = File("Scripts/First.cs", "class First { }");
        var second = File("Scripts/Second.cs", "class Second { }");
        await EvaluateInNewRun(first);

        var result = await EvaluateInNewRun(second);

        result.CompileItems.ShouldMatch([second]);
        evaluator.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task EvaluateAsync_for_a_file_with_no_project_and_directives_of_its_own_evaluates_it()
    {
        var first = File("Scripts/First.cs", "class First { }");
        var tool = File("Scripts/Tool.cs", "#!/usr/bin/env dotnet\n// A tool.\n#:property LangVersion=13\nclass Tool { }");
        await EvaluateInNewRun(first);

        await EvaluateInNewRun(tool);

        evaluator.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task EvaluateAsync_for_a_file_with_no_project_takes_no_directives_from_its_comments()
    {
        var first = File("Scripts/First.cs", "#:property Nullable=enable\nclass First { }");
        var commented = File(
            "Scripts/Commented.cs",
            "/* Once needed:\n#:property LangVersion=13\n*/\n// #:property LangVersion=12\n#:property Nullable=enable\nclass Commented { }");
        await EvaluateInNewRun(first);

        await EvaluateInNewRun(commented);

        evaluator.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task EvaluateAsync_for_files_with_no_project_under_a_build_file_that_can_tell_them_apart_evaluates_each()
    {
        File("Directory.Build.props", "<Project><PropertyGroup Condition=\"'$(MSBuildProjectName)' == 'Tool'\" /></Project>");
        var first = File("Scripts/First.cs", "class First { }");
        var tool = File("Scripts/Tool.cs", "class Tool { }");
        await EvaluateInNewRun(first);

        await EvaluateInNewRun(tool);

        evaluator.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Sweep_removes_the_entries_of_projects_that_are_gone_or_that_no_run_has_used_for_a_month()
    {
        var kept = File("Kept/Kept.csproj");
        await EvaluateInNewRun(kept);
        await EvaluateInNewRun(File("Unused/Unused.csproj"));
        foreach (var entryPath in Directory.GetFiles(CacheDirectory, "*.json"))
            System.IO.File.SetLastWriteTimeUtc(entryPath, DateTime.UtcNow.AddDays(-40));
        await EvaluateInNewRun(kept);
        await EvaluateInNewRun(File("Gone/Gone.csproj"));
        Directory.Delete(Path.Combine(root, "Gone"), true);
        var earlierRequests = evaluator.Requests.Count;

        MSBuildEvaluationCacheSweep.Run(CacheDirectory, null);

        Directory.GetFiles(CacheDirectory, "*.json").ShouldBeSingular();
        await EvaluateInNewRun(kept);
        evaluator.Requests.Count.ShouldBe(earlierRequests);
    }

    [Fact]
    public void Sweep_removes_the_files_of_the_previous_layout_that_no_run_has_written_for_a_month()
    {
        Directory.CreateDirectory(LegacyDirectory);
        var old = Path.Combine(LegacyDirectory, "old.json");
        var recent = Path.Combine(LegacyDirectory, "recent.json");
        System.IO.File.WriteAllText(old, "{}");
        System.IO.File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));
        System.IO.File.WriteAllText(recent, "{}");

        MSBuildEvaluationCacheSweep.Run(CacheDirectory, LegacyDirectory);

        Directory.GetFiles(LegacyDirectory).ShouldMatch([recent]);
    }

    /// <summary>Evaluates as a run of its own would, with a cache that outlives the run.</summary>
    async Task<MSBuildEvaluation> EvaluateInNewRun(string target)
    {
        var sut = new MSBuildEvaluationCache(evaluator, CacheDirectory, null);
        var result = await Evaluate(sut, target);
        await EndRun(sut);
        return result;
    }

    /// <summary>
    /// Asks what a run asks: for a project, what it declares and then what its framework compiles
    /// with, and for a file with no project, what it compiles with.
    /// </summary>
    static async Task<MSBuildEvaluation> Evaluate(MSBuildEvaluationCache sut, string target)
    {
        var isProject = target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        if (isProject)
            await sut.EvaluateAsync(target, "Debug", null, Kind.Declaration, TestContext.Current.CancellationToken);
        return await sut.EvaluateAsync(target, "Debug", isProject ? "net10.0" : null, Kind.Compilation, TestContext.Current.CancellationToken);
    }

    static async Task EndRun(MSBuildEvaluationCache sut)
    {
        sut.Dispose();
        await (sut.Sweeping ?? Task.CompletedTask);
    }

    string File(string name, string content = "")
    {
        var path = Path.GetFullPath(Path.Combine(root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    /// <summary>A file on a drive other than the project's, which no relative path can reach.</summary>
    string[] OnAnotherDrive(string fileName) =>
        OperatingSystem.IsWindows() ? [$"{(char.ToUpperInvariant(root[0]) == 'Z' ? 'Y' : 'Z')}:\\Elsewhere\\{fileName}"] : [];

    static MSBuildEvaluation Success(string[] compileItems, params (string Key, string Value)[] properties) =>
        new(true, properties.ToDictionary(item => item.Key, item => item.Value), compileItems, "");

    static (string Target, string? Framework, Kind Kind) Request(string target, string? framework, Kind kind) => (target, framework, kind);

    sealed class CountingEvaluator : IMSBuildEvaluator
    {
        internal MSBuildEvaluation Answer { get; set; } = Success([], ("TargetFramework", "net10.0"));

        internal List<(string Target, string? Framework, Kind Kind)> Requests { get; } = [];

        public ValueTask<MSBuildEvaluation> EvaluateAsync(
            string target,
            string configuration,
            string? targetFramework,
            Kind kind,
            CancellationToken cancellationToken)
        {
            Requests.Add((target, targetFramework, kind));
            return ValueTask.FromResult(Answer);
        }
    }
}
