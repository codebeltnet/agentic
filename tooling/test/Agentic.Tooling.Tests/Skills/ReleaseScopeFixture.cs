using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Result of one release scope resolution. <see cref="Json"/> is undefined when the resolver failed.</summary>
internal sealed record ReleaseScope(int? ExitCode, string Stdout, string Stderr, JsonElement Json)
{
    public string? Text(string property) => Json.GetProperty(property).GetString();

    /// <summary>The selected commits; every read also checks that <c>selected_commit_count</c> counts exactly these.</summary>
    public string[] Commits
    {
        get
        {
            string[] commits = [.. Json.GetProperty("selected_commits").EnumerateArray().Select(commit => commit.GetString()!)];
            Assert.Equal(commits.Length, Json.GetProperty("selected_commit_count").GetInt32());
            return commits;
        }
    }

    public string[] SupersededTags => [.. Json.GetProperty("superseded_tags").EnumerateArray().Select(tag => tag.GetProperty("tag").GetString()!)];
}

/// <summary>
/// An isolated Git repository that is described as a <c>git fast-import</c> stream, so a whole history costs three Git processes.
/// The publication provider (<c>gh</c>) is always a fake on <c>PATH</c>; no test reaches a network.
/// </summary>
internal sealed class ReleaseScopeFixture : IDisposable
{
    private const string Resolver = "skills/git-keep-a-changelog/scripts/resolve-release-scope.cs";
    private readonly TempDirectory workspace = new();
    private readonly StringBuilder stream = new();
    private readonly Dictionary<int, string> commits = [];
    private int marks;

    public ReleaseScopeFixture()
    {
        Directory.CreateDirectory(Repository);
        GitHub(exitCode: 1, stderr: "the fake provider was not configured");
    }

    public string Repository => workspace.File("repository");

    public string ProgressFile => workspace.File("progress.json");

    public bool ProviderWasCalled => File.Exists(Path.Combine(ProviderDirectory, "called"));

    private string ProviderDirectory => workspace.File("provider");

    public static string Changelog(params string[] versions) =>
        "# Changelog\n" + string.Concat(versions.Select(version => $"\n## [{version}] - 2026-01-01\n\nThis is a minor release.\n"));

    public int Commit(string branch, string path, string content, int? from = null, int? merge = null)
    {
        marks++;
        stream.Append(CultureInfo.InvariantCulture, $"commit refs/heads/{branch}\nmark :{marks}\ncommitter Fixture <fixture@example.invalid> {1790000000 + marks} +0000\n");
        Data($"commit {marks}");
        if (from is not null)
        {
            stream.Append(CultureInfo.InvariantCulture, $"from :{from}\n");
        }

        if (merge is not null)
        {
            stream.Append(CultureInfo.InvariantCulture, $"merge :{merge}\n");
        }

        if (path.Length > 0)
        {
            stream.Append(CultureInfo.InvariantCulture, $"M 100644 inline {path}\n");
            Data(content);
        }

        return marks;
    }

    public int EmptyRoot(string branch) => Commit(branch, string.Empty, string.Empty);

    public void Ref(string name, int commit) => stream.Append(CultureInfo.InvariantCulture, $"reset {name}\nfrom :{commit}\n\n");

    public void AnnotatedTag(string name, int commit)
    {
        stream.Append(CultureInfo.InvariantCulture, $"tag {name}\nfrom :{commit}\ntagger Fixture <fixture@example.invalid> 1790001000 +0000\n");
        Data(name);
    }

    public string Sha(int commit) => commits[commit];

    public string[] Shas(params int[] marks) => [.. marks.Select(Sha)];

    /// <summary>Imports the described history and checks out <paramref name="branch"/> without a worktree.</summary>
    public Task ImportAsync(string branch) => ImportAsync(branch, stream.ToString());

    public async Task ImportAsync(string branch, string fastImport)
    {
        await GitAsync("init", "-q");
        await GitWithInputAsync(fastImport.ReplaceLineEndings("\n"), ["fast-import", "--quiet", "--export-marks=.git/marks"]);
        await GitAsync("symbolic-ref", "HEAD", "refs/heads/" + branch);
        foreach (var line in await File.ReadAllLinesAsync(Path.Combine(Repository, ".git", "marks"), TestContext.Current.CancellationToken))
        {
            var separator = line.IndexOf(' ', StringComparison.Ordinal);
            commits[int.Parse(line[1..separator], CultureInfo.InvariantCulture)] = line[(separator + 1)..];
        }
    }

    public Task<string> GitAsync(params string[] arguments) => GitWithInputAsync(null, arguments);

    /// <summary>Configures the fake <c>gh</c>. <paramref name="releases"/> are "tag draft" pairs as the resolver requests them.</summary>
    public void GitHub(int exitCode = 0, string stderr = "", params (string Tag, bool Draft)[] releases)
    {
        Directory.CreateDirectory(ProviderDirectory);
        File.WriteAllText(Path.Combine(ProviderDirectory, "stdout.txt"), string.Concat(releases.Select(release => $"{release.Tag}\t{(release.Draft ? "true" : "false")}\n")));
        File.WriteAllText(Path.Combine(ProviderDirectory, "stderr.txt"), stderr + "\n");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(ProviderDirectory, "gh.cmd"), $"@echo off\r\necho called>\"%~dp0called\"\r\ntype \"%~dp0stdout.txt\"\r\ntype \"%~dp0stderr.txt\" 1>&2\r\nexit /b {exitCode}\r\n");
        }
        else
        {
            var script = Path.Combine(ProviderDirectory, "gh");
            File.WriteAllText(script, $"#!/bin/sh\nd=$(dirname \"$0\")\necho called > \"$d/called\"\ncat \"$d/stdout.txt\"\ncat \"$d/stderr.txt\" >&2\nexit {exitCode}\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Writes a publication evidence file and returns the resolver arguments that select it.</summary>
    public string[] Evidence(string[] channels, params (string Version, string Channel, string Status, string Authority)[] evidence)
    {
        var path = workspace.File("evidence.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            channels,
            channels_source = "docs/release.md",
            evidence = evidence.Select(entry => new { version = entry.Version, channel = entry.Channel, status = entry.Status, authority = entry.Authority, source = "fixture" }),
        }));
        return ["--publication-evidence", path];
    }

    /// <summary>The operator states that none of the versions was distributed through any channel.</summary>
    public string[] OperatorSaysUnpublished(params string[] versions) => Evidence([], [.. versions.Select(version => (version, "*", "unpublished", "operator"))]);

    public async Task<ReleaseScope> ResolveAsync(params string[] arguments)
    {
        var environment = new Dictionary<string, string> { ["PATH"] = ProviderDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };
        var result = await SkillScript.RunAsync(
            "dotnet",
            [await BuiltSkillApp.GetAsync(Resolver), "--repository", Repository, .. arguments],
            Repository,
            environment,
            TestContext.Current.CancellationToken);
        var json = result.ExitCode is 0 or 2 ? JsonDocument.Parse(result.Stdout).RootElement : default;
        return new ReleaseScope(result.ExitCode, result.Stdout, result.Stderr, json);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(workspace.Path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        workspace.Dispose();
    }

    private async Task<string> GitWithInputAsync(string? input, string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repository, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        if (input is not null)
        {
            await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input), TestContext.Current.CancellationToken);
        }

        process.StandardInput.Close();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {await stderr}");
        return await stdout;
    }

    private void Data(string content) =>
        stream.Append(CultureInfo.InvariantCulture, $"data {Encoding.UTF8.GetByteCount(content)}\n{content}\n");
}
