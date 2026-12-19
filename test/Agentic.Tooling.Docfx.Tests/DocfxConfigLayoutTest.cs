using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>docfx.json discovery and reading: site URL, overwrite layout, default framework, output destinations, Markdown globbing and generated output.</summary>
public sealed class DocfxConfigLayoutTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void ResolveDocfxPath_ShouldPreferTheConventionalWorkspaceThenRootThenExplicitFile()
    {
        Assert.Null(ResolveDocfxPath(_temp.Path, null));
        Assert.Null(ResolveDocfxPath(_temp.Path, "missing.json"));
        var root = _temp.Write("docfx.json", "{}");
        Assert.Equal(root, ResolveDocfxPath(_temp.Path, null));
        var custom = _temp.Write("custom.json", "{}");
        Assert.Equal(custom, ResolveDocfxPath(_temp.Path, "custom.json"));
        var conventional = _temp.Write(".docfx/docfx.json", "{}");
        Assert.Equal(conventional, ResolveDocfxPath(_temp.Path, null));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"build": 1}""")]
    [InlineData("""{"build": {}}""")]
    [InlineData("""{"build": {"sitemap": 1}}""")]
    [InlineData("""{"build": {"sitemap": {}}}""")]
    [InlineData("""{"build": {"sitemap": {"baseUrl": 42}}}""")]
    [InlineData("""{"build": {"sitemap": {"baseUrl": " / "}}}""")]
    public void ReadDocfxSiteBaseUrl_ShouldIgnoreAnythingButANonEmptyBaseUrl(string json)
    {
        Assert.Null(ReadDocfxSiteBaseUrl(_temp.Write("url.json", json)));
    }

    [Fact]
    public void ReadDocfxSiteBaseUrl_ShouldTrimTheTrailingSlash()
    {
        Assert.Null(ReadDocfxSiteBaseUrl(_temp.Combine("missing-url.json")));
        Assert.Equal("https://docs.example.com", ReadDocfxSiteBaseUrl(_temp.Write("url.json", """{"build": {"sitemap": {"baseUrl": "https://docs.example.com/"}}}""")));
    }

    private Report Validate(string docfxPath, string workspace)
    {
        var report = new Report();
        ValidateApiOverwriteLayout(_temp.Path, docfxPath, workspace, report);
        return report;
    }

    [Fact]
    public void ValidateApiOverwriteLayout_ShouldSkipWorkspacesWithoutApiPagesOrBuildSection()
    {
        var other = _temp.Write("other-ws/docfx.json", "{}");
        var conventional = _temp.Write(".docfx/docfx.json", "{}");
        var bad = _temp.Write(".docfx/bad.json", "{ invalid");

        Assert.Empty(Validate(other, _temp.Combine("other-ws")).Errors);
        Assert.Single(Validate(bad, _temp.Combine(".docfx")).Warnings);
        Assert.Empty(Validate(conventional, _temp.Combine(".docfx")).Errors);
    }

    [Fact]
    public void ValidateApiOverwriteLayout_ShouldAcceptExcludedContentWithOverwritePages()
    {
        var docfx = _temp.Write(".docfx/docfx.json", """
            {
              "build": {
                "content": [{ "files": ["articles/**.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }]
              }
            }
            """);

        Assert.Empty(Validate(docfx, _temp.Combine(".docfx")).Errors);
    }

    [Fact]
    public void ValidateApiOverwriteLayout_ShouldReportInvalidConfigMisplacedPagesAndSyntheticUidFileNames()
    {
        _temp.Write(".docfx/api/toc.md", "# toc");
        _temp.Write(".docfx/api/Misplaced.md", "# misplaced");
        _temp.Write(".docfx/api/types/Demo.Ext.%3cG%3e%2412345678.md", "# synthetic");
        _temp.Write(".docfx/api/types/Demo.Good.md", "# good");
        var docfx = _temp.Write(".docfx/docfx.json", """
            {
              "build": {
                "content": ["api/**/*.md", "api/namespaces/**/*.md", "api/types/**/*.md", { "files": ["docs/*.md"], "exclude": ["api/namespaces/*.md", "api/types/*.md", " "] }, 123],
                "overwrite": "api/**/*.md"
              }
            }
            """);

        Assert.Equal(3, Validate(docfx, _temp.Combine(".docfx")).Errors.Count);
    }

    [Theory]
    [InlineData("api/namespaces")]
    [InlineData("api")]
    public void ValidateApiOverwriteLayout_ShouldValidateAnyWorkspaceThatHasApiPages(string apiDirectory)
    {
        Directory.CreateDirectory(_temp.Combine([.. ("ws/" + apiDirectory).Split('/')]));
        var docfx = _temp.Write("ws/docfx.json", """{"build": {}}""");

        Assert.Single(Validate(docfx, _temp.Combine("ws")).Errors);
    }

    [Fact]
    public void PatternHelpers_ShouldNormalizeAndRecognizeNearMisses()
    {
        Assert.Equal("", NormalizeDocfxPattern(null));
        Assert.False(LooksLikeDocfxPatternNearMiss(" ", "api/foo"));
        Assert.True(LooksLikeDocfxPatternNearMiss("api/other", "api/foo"), "an api/ segment near miss");
        Assert.True(LooksLikeDocfxPatternNearMiss("custom/fo", "custom/foo"), "a Levenshtein distance of at most 3");
        Assert.False(LooksLikeDocfxPatternNearMiss("completely/different", "custom/foo"));
    }

    [Theory]
    [InlineData("{}", null, 0)]
    [InlineData("{ bad", null, 1)]
    [InlineData("""{"metadata": {"properties": {"TargetFramework": " net10.0 "}}}""", "net10.0", 0)]
    [InlineData("""{"metadata": [123, {}, {"properties": 1}, {"properties": {}}, {"properties": {"TargetFramework": 1}}, {"properties": {"TargetFramework": "  "}}]}""", null, 0)]
    [InlineData("""{"metadata": [{"properties": {"TargetFramework": "net8.0"}}, {"properties": {"TargetFramework": "net10.0"}}]}""", null, 1)]
    public void ResolveDefaultFramework_ShouldReturnOnlyASingleDeclaredFramework(string json, string? framework, int warnings)
    {
        var report = new Report();

        Assert.Equal(framework, ResolveDefaultFramework(_temp.Write("fw.json", json), report));
        Assert.Equal(warnings, report.Warnings.Count);
    }

    [Fact]
    public void Destinations_ShouldWarnOnInvalidJsonAndResolveRelativeToTheWorkspace()
    {
        var workspace = _temp.Combine(".docfx");
        var dest = _temp.Write("dest.json", "{ bad");
        var metadataReport = new Report();
        var buildReport = new Report();

        Assert.Empty(ResolveMetadataDestinations(dest, workspace, metadataReport));
        Assert.Single(metadataReport.Warnings);
        Assert.Empty(ResolveBuildOutputDestinations(dest, workspace, buildReport));
        Assert.Single(buildReport.Warnings);

        File.WriteAllText(dest, "{}");
        Assert.Empty(ResolveMetadataDestinations(dest, workspace, new Report()));
        Assert.Empty(ResolveBuildOutputDestinations(dest, workspace, new Report()));

        File.WriteAllText(dest, """{"metadata": [1, {}, {"dest": 1}, {"dest": "  "}], "build": {"dest": "  "}}""");
        Assert.Single(ResolveMetadataDestinations(dest, workspace, new Report())); // the default api destination
        Assert.Empty(ResolveBuildOutputDestinations(dest, workspace, new Report()));

        File.WriteAllText(dest, """{"metadata": [{"dest": "api-out"}], "build": {"dest": "_site"}}""");
        Assert.Equal(Path.GetFullPath("api-out", workspace), ResolveMetadataDestinations(dest, workspace, new Report()).First());
        Assert.Equal(Path.GetFullPath("_site", workspace), ResolveBuildOutputDestinations(dest, workspace, new Report()).First());
    }

    [Fact]
    public void GeneratedOutput_ShouldBeEnumeratedAndOnlyDeletableBelowTheRepository()
    {
        var meta = _temp.Combine("gen-meta");
        _temp.Write("gen-meta/a.yml", "x");
        _temp.Write("gen-meta/.manifest", "x");
        _temp.Write("gen-meta/api.manifest", "x");
        _temp.Write(".docfx/api/Page.md", "# page");
        Directory.CreateDirectory(_temp.Combine("empty-dir"));

        Assert.Equal(3, EnumerateGeneratedMetadataFiles(meta).Count());
        Assert.True(IsSafeGeneratedOutputDirectory(meta, _temp.Path));
        Assert.False(IsSafeGeneratedOutputDirectory(_temp.Path, _temp.Path), "the repository root");
        Assert.False(IsSafeGeneratedOutputDirectory(Path.GetTempPath(), _temp.Path), "a parent directory");
        Assert.False(ContainsAuthoredOrSourceFiles(_temp.Combine("empty-dir")));
        Assert.True(ContainsAuthoredOrSourceFiles(_temp.Combine(".docfx", "api")));
        Assert.Equal("gen-meta/a.yml", Rel(_temp.Path, Path.Combine(meta, "a.yml")));
        Assert.Equal("fallback", Rel("", "fallback"));
    }

    private string MarkdownRepository()
    {
        _temp.Write("md-repo/.docfx/docs/guide.md", "# guide");
        _temp.Write("md-repo/.docfx/docs/a1.md", "# a1");
        _temp.Write("md-repo/.docfx/docs/sub/deep.md", "# deep");
        _temp.Write("md-repo/.docfx/docs/sub/skip.md", "# skip");
        _temp.Write("md-repo/.docfx/docs/bin/ignored.md", "# bin");
        _temp.Write("md-repo/.docfx/root.md", "# root");
        return _temp.Combine("md-repo");
    }

    [Fact]
    public void DiscoverMarkdown_ShouldFallBackToAWorkspaceScanOnlyOutsideTheRepositoryRoot()
    {
        var repo = MarkdownRepository();
        var workspace = Path.Combine(repo, ".docfx");
        var badReport = new Report();
        var rootReport = new Report();

        var fallback = DiscoverMarkdown(repo, _temp.Write("md-repo/.docfx/bad.json", "{ bad"), workspace, badReport);
        var rootSkipped = DiscoverMarkdown(repo, _temp.Write("md-repo/docfx.json", "{}"), repo, rootReport);

        Assert.Single(badReport.Warnings);
        Assert.Equal(5, fallback.Count); // the workspace scan skips bin/
        Assert.Empty(rootSkipped);
        Assert.Single(rootReport.Warnings); // DOCFX_MARKDOWN_DISCOVERY_SKIPPED
    }

    [Fact]
    public void DiscoverMarkdown_ShouldExpandConfiguredContentAndOverwriteGlobs()
    {
        var repo = MarkdownRepository();
        var workspace = Path.Combine(repo, ".docfx");
        var configured = _temp.Write("md-repo/.docfx/docfx.json", """
            {
              "build": {
                "content": [
                  "root.md",
                  {
                    "src": "docs",
                    "files": ["a?.md", "**/*.md", "sub/**", "*.yml", " ", "no-such-dir/nope.md", 99],
                    "exclude": ["**/skip.md"]
                  },
                  {
                    "src": "docs",
                    "files": "guide.md"
                  },
                  {
                    "files": 42
                  },
                  123
                ],
                "overwrite": {
                  "files": ["*.md"]
                }
              }
            }
            """);
        var partial = _temp.Write("md-repo/.docfx/partial.json", """{"build": {"content": [{"files": ["docs/*"]}]}}""");

        Assert.Equal(4, DiscoverMarkdown(repo, configured, workspace, new Report()).Count); // skip.md and bin/ are excluded
        Assert.True(DiscoverMarkdown(repo, partial, workspace, new Report()).Count >= 2, "a trailing wildcard matches docs/*");
    }

    [Fact]
    public void FileGlobbing_ShouldTolerateMissingRootsInvalidPatternsAndDriveRoots()
    {
        Directory.CreateDirectory(_temp.Combine("empty-dir"));

        Assert.Empty(EnumerateFiles(_temp.Combine("nonexistent"), "*.md"));
        Assert.Empty(EnumerateFiles(_temp.Combine("empty-dir"), "bad\0pat"));
        Assert.Equal(_temp.Path, ResolveGlobSearchRoot(_temp.Path, Path.GetPathRoot(_temp.Path)!));
    }

    [Fact]
    public void TryDeleteDirectory_ShouldIgnoreMissingDirectoriesAndFailedDeletes()
    {
        TryDeleteDirectory(_temp.Combine("never-created"));
        var deletable = _temp.Combine("deletable");
        Directory.CreateDirectory(deletable);
        TryDeleteDirectory(deletable);
        Assert.False(Directory.Exists(deletable));

        // On Windows an exclusively locked file makes the delete fail; elsewhere the lock is advisory and the delete succeeds.
        var locked = _temp.Combine("locked");
        Directory.CreateDirectory(locked);
        using (new FileStream(Path.Combine(locked, "held.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            TryDeleteDirectory(locked);
        }
        Assert.Equal(OperatingSystem.IsWindows(), Directory.Exists(locked));
    }
}
