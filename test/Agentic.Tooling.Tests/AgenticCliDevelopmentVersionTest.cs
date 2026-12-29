using System.IO.Compression;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The version of development builds in real Git checkouts, against folder and loopback package sources: never nuget.org,
/// whose latest version changes. <see cref="AgenticCliVersionTest"/> covers the release authority that comes first.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AgenticCliDevelopmentVersionTest(ITestOutputHelper output) : Test(output)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("branch", null)]
    [InlineData("main", null)]
    [InlineData("detached", null)]
    [InlineData("worktree", null)]
    [InlineData("detached", "hardlink")]
    public async Task ResolveAsync_ShouldDeriveATemporaryVersionThatHasNoReleaseAuthority(string checkout, string? pullRequestHead)
    {
        using var temp = new TempDirectory();
        var repository = await CreateRepositoryAsync(temp, checkout == "branch" ? "hardlink" : "main");
        // The tag of an earlier release is not on HEAD, and its version is not what the source publishes.
        await GitAsync(repository, "tag", "v0.40.0");
        await GitAsync(repository, "commit", "--allow-empty", "-m", "next");
        if (checkout == "detached") await GitAsync(repository, "checkout", "--quiet", "--detach");
        if (checkout == "worktree")
        {
            await GitAsync(repository, "worktree", "add", "--quiet", "-b", "linked", temp.File("linked"));
            repository = temp.File("linked");
        }

        string? Environment(string name) => name == "GITHUB_HEAD_REF" ? pullRequestHead : null;
        // Numeric, not textual, order; the prerelease of a higher version does not count.
        var source = Source(temp, "0.9.0", "0.18.0", "0.10.5", "1.0.0-rc.1");

        var resolved = await AgenticCliDevelopmentVersion.ResolveAsync(repository, officialSource: source, getEnvironmentVariable: Environment, cancellationToken: Cancellation);

        Assert.Equal("0.18.1", resolved.Version);
        Assert.True(resolved.IsTemporary);
        await Assert.ThrowsAsync<InvalidDataException>(() => AgenticCliVersion.ResolveAsync(repository, getEnvironmentVariable: Environment, cancellationToken: Cancellation));
    }

    [Theory]
    [InlineData("v0.19.0/topic", null, null, "0.19.0")]
    [InlineData("hardlink", "1.0.0", null, "1.0.0")]
    [InlineData("hardlink", null, "v0.18.0", "0.18.0")]
    public async Task ResolveAsync_ShouldPreferAnAuthoritativeVersionWithoutAskingTheSource(string branch, string? explicitVersion, string? tag, string expected)
    {
        using var temp = new TempDirectory();
        var repository = await CreateRepositoryAsync(temp, branch);
        if (tag is not null) await GitAsync(repository, "tag", tag);

        var resolved = await AgenticCliDevelopmentVersion.ResolveAsync(repository, explicitVersion, ContributorPackageTest.UnreachableSource, _ => null, Cancellation);

        Assert.Equal(expected, resolved.Version);
        Assert.False(resolved.IsTemporary);
    }

    [Fact]
    public async Task ResolveAsync_ShouldRejectUnusableVersionInputInsteadOfReplacingIt()
    {
        using var temp = new TempDirectory();
        var repository = await CreateRepositoryAsync(temp, "hardlink");
        var source = Source(temp, "0.18.0");
        Task<DevelopmentVersion> ResolveAsync(string? version = null, Dictionary<string, string>? environment = null) =>
            AgenticCliDevelopmentVersion.ResolveAsync(repository, version, source, name => environment?.GetValueOrDefault(name), Cancellation);

        await Assert.ThrowsAsync<ArgumentException>(() => ResolveAsync("not-a-version"));
        await Assert.ThrowsAsync<ArgumentException>(() => ResolveAsync("1.0.0-rc.1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => ResolveAsync(environment: new() { ["GITHUB_HEAD_REF"] = "v1.0.0-rc.1/preview" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => ResolveAsync(environment: new() { ["GITHUB_REF_TYPE"] = "tag", ["GITHUB_REF_NAME"] = "v0.19.0" }));

        await GitAsync(repository, "tag", "v0.18.0");
        await GitAsync(repository, "tag", "v0.18.1");
        var ambiguous = await Assert.ThrowsAsync<InvalidDataException>(() => ResolveAsync());
        Assert.Contains("multiple release tags", ambiguous.Message, StringComparison.Ordinal);
        await GitAsync(repository, "checkout", "--quiet", "-b", "v1.0.0-rc.1/preview");
        var prerelease = await Assert.ThrowsAsync<InvalidDataException>(() => ResolveAsync());
        // validate-local has no such option, so the shared diagnostic must not suggest it.
        Assert.DoesNotContain("--version", ambiguous.Message + prerelease.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveAsync_ShouldFailWithARemedyWhenTheOfficialVersionIsUnknown(bool isSourceReadable)
    {
        using var temp = new TempDirectory();
        var repository = await CreateRepositoryAsync(temp, "hardlink");
        var source = isSourceReadable ? Source(temp, "1.0.0-rc.1") : "https://127.0.0.1:9/v3/index.json";

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => AgenticCliDevelopmentVersion.ResolveAsync(repository, officialSource: source, getEnvironmentVariable: _ => null, cancellationToken: Cancellation));

        Assert.Contains(source, failure.Message, StringComparison.Ordinal);
        Assert.Equal(isSourceReadable, failure.Message.Contains("publishes no stable", StringComparison.Ordinal));
        Assert.Contains("v<version>/<topic>", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--version", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindLatestOfficialAsync_ShouldLeaveOutUnlistedVersions()
    {
        await using var server = new FeedServer();
        using var temp = new TempDirectory();
        var packages = Source(temp, "0.18.0", "0.20.0");

        var official = await AgenticCliDevelopmentVersion.FindLatestOfficialAsync(ServeOfficial(server, packages, listed: ["0.18.0"], unlisted: ["0.20.0"]), temp.File("http-cache"), Cancellation);

        Assert.True(official.Known, official.Detail);
        Assert.Equal("0.18.0", official.Latest);
    }

    /// <summary>Serves the packages in <paramref name="folder"/> as NuGet.org does: an unlisted version can be acquired, but no search returns it.</summary>
    internal static string ServeOfficial(FeedServer server, string folder, string[] listed, string[] unlisted)
    {
        var id = AgenticCliVersion.PackageId.ToLowerInvariant();
        var versions = listed.Concat(unlisted).Order(StringComparer.Ordinal).ToArray();
        var entries = versions.Select(version =>
        {
            var content = $"/flat/{id}/{version}/{id}.{version}.nupkg";
            server.Files[content] = Path.Combine(folder, $"{AgenticCliVersion.PackageId}.{version}.nupkg");
            return $$"""{ "@id": "{{server.Url}}/reg/{{id}}/{{version}}.json", "packageContent": "{{server.Url}}{{content}}", "catalogEntry": { "@id": "{{server.Url}}/c/{{version}}", "id": "{{AgenticCliVersion.PackageId}}", "version": "{{version}}", "listed": {{(listed.Contains(version) ? "true" : "false")}}, "authors": "test", "description": "test" } }""";
        });
        server.Package(id, versions);
        server.Routes[$"/reg/{id}/index.json"] = (200, $$"""{ "count": 1, "items": [ { "@id": "{{server.Url}}/reg/{{id}}/page", "count": {{versions.Length}}, "lower": "{{versions[0]}}", "upper": "{{versions[^1]}}", "items": [ {{string.Join(", ", entries)}} ] } ] }""", 0);
        server.Routes["/v3/index.json"] = (200, $$"""{ "version": "3.0.0", "resources": [ { "@id": "{{server.Url}}/reg/", "@type": "RegistrationsBaseUrl/3.6.0" }, { "@id": "{{server.Url}}/reg/", "@type": "RegistrationsBaseUrl" }, { "@id": "{{server.Url}}/flat/", "@type": "PackageBaseAddress/3.0.0" }, { "@id": "{{server.Url}}/query", "@type": "SearchQueryService" } ] }""", 0);
        return $"{server.Url}/v3/index.json";
    }

    [Fact]
    public async Task Commands_ShouldKeepTheAuthoritativeVersionApartFromTheDevelopmentVersion()
    {
        using var temp = new TempDirectory();
        var repository = await CreateRepositoryAsync(temp, "hardlink");
        var tooling = typeof(AgenticCliVersion).Assembly.Location;
        var environment = new Dictionary<string, string> { ["GITHUB_HEAD_REF"] = "", ["GITHUB_REF_TYPE"] = "", ["GITHUB_REF_NAME"] = "" };

        var authoritative = await SkillScript.RunAsync("dotnet", [tooling, "cli-version", "--repository-root", repository], repository, environment, Cancellation);
        var development = await SkillScript.RunAsync("dotnet", [tooling, "cli-development-version", "--repository-root", repository, "--official-source", Source(temp, "0.18.0")], repository, environment, Cancellation);

        Assert.Equal((1, string.Empty), (authoritative.ExitCode, authoritative.Stdout));
        Assert.True(development.ExitCode == 0, development.Stderr);
        Assert.Equal("0.18.1", development.Stdout.Trim());
        Assert.Contains("without release authority", development.Stderr, StringComparison.Ordinal);
    }

    private static string Source(TempDirectory temp, params string[] versions)
    {
        var source = Directory.CreateDirectory(temp.File("official")).FullName;
        foreach (var version in versions)
        {
            using var package = ZipFile.Open(Path.Combine(source, $"{AgenticCliVersion.PackageId}.{version}.nupkg"), ZipArchiveMode.Create);
            using var writer = new StreamWriter(package.CreateEntry($"{AgenticCliVersion.PackageId}.nuspec").Open());
            writer.Write($"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd"><metadata><id>{AgenticCliVersion.PackageId}</id><version>{version}</version><authors>test</authors><description>test</description></metadata></package>
                """);
        }

        return source;
    }

    private static async Task<string> CreateRepositoryAsync(TempDirectory temp, string branch)
    {
        var repository = Directory.CreateDirectory(temp.File("repository")).FullName;
        await GitAsync(repository, "init", "--quiet", "-b", branch);
        await GitAsync(repository, "commit", "--allow-empty", "-m", "seed");
        return repository;
    }

    private static async Task GitAsync(string root, params string[] arguments)
    {
        var outcome = await ChildProcess.RunAsync(new ChildProcessRequest("git", ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", .. arguments], root, Timeout: TimeSpan.FromSeconds(30)),
            (_, _) => { }, onStarted: null, Cancellation);
        Assert.Equal(0, outcome.ExitCode);
    }
}
