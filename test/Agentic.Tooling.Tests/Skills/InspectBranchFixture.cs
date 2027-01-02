using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.BranchInspection;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>One path that a fixture commit writes, or deletes when <paramref name="Content"/> is <see langword="null"/>.</summary>
internal sealed record Change(string Path, string? Content, string Mode = "100644");

/// <summary>A local history for <c>inspect-branch</c>, described as one <c>git fast-import</c> stream. It has no remote, only remote-tracking refs.</summary>
internal sealed class InspectBranchFixture : IDisposable
{
    public const string Feature = "refs/heads/v1.1.0/feature";
    public const string OriginMain = "refs/remotes/origin/main";
    private readonly ReleaseScopeFixture repository = new();
    private readonly StringBuilder stream = new();
    private int marks;

    public string Directory => repository.Repository;

    /// <summary>Distinct lines, long enough for Git to recognize a renamed or copied file after an edit.</summary>
    public static string Lines(string name, int count) =>
        string.Concat(Enumerable.Range(1, count).Select(line => string.Create(CultureInfo.InvariantCulture, $"{name} line {line}\n")));

    public int Commit(string reference, int? from, Change[] changes, int? merge = null, string author = "Alice", string subject = "change")
    {
        marks++;
        stream.Append(CultureInfo.InvariantCulture, $"commit {reference}\nmark :{marks}\n");
        foreach (var role in new[] { "author", "committer" })
        {
            stream.Append(CultureInfo.InvariantCulture, $"{role} {author} <{author.ToLowerInvariant()}@example.invalid> {1790000000 + marks} +0000\n");
        }

        Data(subject);
        if (from is not null) stream.Append(CultureInfo.InvariantCulture, $"from :{from}\n");
        if (merge is not null) stream.Append(CultureInfo.InvariantCulture, $"merge :{merge}\n");
        foreach (var change in changes)
        {
            if (change.Content is null)
            {
                stream.Append(CultureInfo.InvariantCulture, $"D {change.Path}\n");
                continue;
            }

            stream.Append(CultureInfo.InvariantCulture, $"M {change.Mode} inline {change.Path}\n");
            Data(change.Content);
        }

        return marks;
    }

    public void Ref(string name, int commit) => stream.Append(CultureInfo.InvariantCulture, $"reset {name}\nfrom :{commit}\n\n");

    public Task ImportAsync(string reference = Feature) => repository.ImportAsync(reference["refs/heads/".Length..], stream.ToString());

    public string Sha(int commit) => repository.Sha(commit);

    public Task<string> GitAsync(params string[] arguments) => repository.GitAsync(arguments);

    public BranchComparisonReader Reader(string? directory = null) => new(directory ?? Directory, TestContext.Current.CancellationToken);

    public static CommandArguments Options(params string[] arguments) => CommandArguments.Parse(arguments, ["base", "head", "range", "from", "to"], []);

    public Task<BranchComparison> ResolveAsync(params string[] arguments) => Reader().ResolveAsync(Options(arguments));

    public async Task<string> RefusalAsync(params string[] arguments) =>
        (await Assert.ThrowsAsync<ComparisonException>(() => ResolveAsync(arguments))).Reason;

    /// <summary>Resolves a comparison and returns each changed path as <c>status [old path] path</c>.</summary>
    public async Task<(BranchComparison Scope, string[] Rows)> InspectAsync(params string[] arguments)
    {
        var scope = await ResolveAsync(arguments);
        return (scope, Rows(await Reader().ReadInventoryAsync(scope)));
    }

    public static string[] Rows(IReadOnlyList<ChangedFile> files) => [.. files.Select(file => string.Join(" | ", new[] { file.Status, file.OldPath, file.Path }.OfType<string>()))];

    public async Task<string> PatchAsync(BranchComparison scope, params string[] paths) => (await Reader().ReadPatchAsync(scope, paths)).Patch;

    /// <summary>Runs the built tool as the skill does.</summary>
    public Task<SkillScriptResult> RunAsync(string directory, params string[] arguments) =>
        SkillScript.RunAsync("dotnet", [.. AgenticCli.Command("inspect-branch"), .. arguments], directory, null, TestContext.Current.CancellationToken);

    public async Task<JsonElement> RunJsonAsync(string directory, int exitCode, params string[] arguments)
    {
        var run = await RunAsync(directory, arguments);
        Assert.True(run.ExitCode == exitCode, $"Expected exit {exitCode}, got {run.ExitCode}. {run.Stdout} {run.Stderr}");
        return JsonDocument.Parse(run.Stdout).RootElement;
    }

    /// <summary>Lets a branch track its copy on origin, as after <c>git push --set-upstream</c>.</summary>
    public async Task TrackAsync(string branch)
    {
        await GitAsync("config", "remote.origin.url", "https://example.invalid/repository.git");
        await GitAsync("config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        await GitAsync("config", $"branch.{branch}.remote", "origin");
        await GitAsync("config", $"branch.{branch}.merge", $"refs/heads/{branch}");
    }

    public void Dispose() => repository.Dispose();

    private void Data(string content) => stream.Append(CultureInfo.InvariantCulture, $"data {Encoding.UTF8.GetByteCount(content)}\n{content}\n");
}
