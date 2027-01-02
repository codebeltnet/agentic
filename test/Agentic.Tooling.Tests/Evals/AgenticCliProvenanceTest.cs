using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Agentic.Cli.Installation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Which <c>Codebelt.Agentic.Cli</c> an evaluation uses, and how it is identified. Packages are stand-in files; nothing is packed or run.</summary>
public sealed class AgenticCliProvenanceTest(ITestOutputHelper output) : Test(output)
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("0.19.0", "0.19.0", "published", null)]
    [InlineData("0.19.0", "0.19.0+1f2e3d4c", "published", null)]
    [InlineData("0.20.0", "0.20.0+local.0123456789ab", "development", "0123456789ab")]
    public async Task ResolveAsync_ShouldPreserveTheIdentityOfAnAcquiredPackage(string version, string build, string kind, string? fingerprint)
    {
        using var temp = new TempDirectory();
        var (directory, package) = Acquire(temp, version, "bytes");

        using var resolved = await AgenticCliPackage.ResolveAsync(Acquired(build), directory, Skill(temp.File("consumer")), null, Token);

        Assert.Equal((version, build, kind, fingerprint), (Text(resolved, "version"), Text(resolved, "build"), Text(resolved, "kind"), resolved.Record["source_fingerprint"]?.ToString()));
        Assert.Equal((EvalPaths.FileSha256Hex(package), "acquired", "default"), (Text(resolved, "sha256"), Text(resolved, "source"), Text(resolved, "selection")));
        Assert.DoesNotContain(temp.Path.Replace("\\", "\\\\", StringComparison.Ordinal), resolved.Record.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveAsync_ShouldTellDifferentContentOfOneVersionApart()
    {
        using var temp = new TempDirectory();
        var skill = Skill(temp.File("consumer"));
        using var first = await AgenticCliPackage.ResolveAsync(Acquired("0.20.0+local.aaaaaaaaaaaa"), Acquire(temp, "0.20.0", "first", "one").Directory, skill, null, Token);
        using var second = await AgenticCliPackage.ResolveAsync(Acquired("0.20.0+local.bbbbbbbbbbbb"), Acquire(temp, "0.20.0", "second", "two").Directory, skill, null, Token);

        Assert.Equal(Text(first, "version"), Text(second, "version"));
        Assert.NotEqual(Text(first, "sha256"), Text(second, "sha256"));
        Assert.NotEqual(Text(first, "source_fingerprint"), Text(second, "source_fingerprint"));
    }

    [Fact]
    public async Task ResolveAsync_ShouldFailWhenTheAcquiredPackageLeftTheCache()
    {
        using var temp = new TempDirectory();
        var (directory, package) = Acquire(temp, "0.19.0", "bytes");
        File.Delete(package);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AgenticCliPackage.ResolveAsync(Acquired("0.19.0"), directory, Skill(temp.File("consumer")), null, Token));

        Assert.Contains("missing from its NuGet cache", error.Message, StringComparison.Ordinal);
        Assert.Contains("--no-http-cache", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_ShouldNeverPrepareWithoutAnIdentityForACopyThatWasOnlyBuilt()
    {
        using var temp = new TempDirectory();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AgenticCliPackage.ResolveAsync(new ToolInstallation("0.19.0", ToolOrigin.Unpackaged), temp.File("somewhere"), Skill(temp.File("consumer")), null, Token));

        Assert.Contains("cannot be identified", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.19.0", "0.19.0")]
    [InlineData("0.20.0", "0.20.0+local.aaaaaaaaaaaa")]
    public async Task ResolveAsync_ShouldRefuseAnotherBuildThanTheCheckoutOfTheSkillUnlessItIsNamed(string version, string build)
    {
        using var temp = new TempDirectory();
        var skill = Skill(Path.Combine(Checkout(temp.File("checkout")), "skills"));
        var (directory, _) = Acquire(temp, version, "bytes");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AgenticCliPackage.ResolveAsync(Acquired(build), directory, skill, null, Token));
        using var selected = await AgenticCliPackage.ResolveAsync(Acquired(build), directory, skill, version, Token);

        Assert.Contains(AgenticCliBuild.Fingerprint(temp.File("checkout")), error.Message, StringComparison.Ordinal);
        Assert.Contains($"--cli-version {version}", error.Message, StringComparison.Ordinal);
        Assert.Equal("explicit", Text(selected, "selection"));
    }

    [Fact]
    public async Task ResolveAsync_ShouldAcceptTheActivatedBuildOfTheCheckout()
    {
        using var temp = new TempDirectory();
        var checkout = Checkout(temp.File("checkout"));
        var (directory, _) = Acquire(temp, "0.20.0", "bytes");

        using var resolved = await AgenticCliPackage.ResolveAsync(Acquired($"0.20.0+local.{AgenticCliBuild.Fingerprint(checkout)}"), directory, Skill(Path.Combine(checkout, "skills")), null, Token);

        Assert.Equal("default", Text(resolved, "selection"));
    }

    [Fact]
    public async Task ResolveAsync_ShouldRefuseABuildOfAnotherCheckoutBeforePacking()
    {
        using var temp = new TempDirectory();
        var skill = Skill(Path.Combine(Checkout(temp.File("first")), "skills"));
        var other = Checkout(temp.File("second"));
        File.AppendAllText(Path.Combine(other, AgenticCliVersion.Project), "<!-- other -->");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AgenticCliPackage.ResolveAsync(new ToolInstallation("0.20.0", ToolOrigin.Unpackaged), Path.Combine(other, "src"), skill, null, Token));

        Assert.Contains("Nothing was prepared", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_ShouldNotPretendToSelectAVersionThatIsNotRunning()
    {
        using var temp = new TempDirectory();
        var (directory, _) = Acquire(temp, "0.20.0", "bytes");

        var error = await Assert.ThrowsAsync<ArgumentException>(() => AgenticCliPackage.ResolveAsync(Acquired("0.20.0"), directory, Skill(temp.File("consumer")), "0.19.0", Token));

        Assert.Contains("dnx Codebelt.Agentic.Cli@0.19.0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InputIdentity_ShouldFollowSourcesForDevelopmentAndBytesForPublishedPackages()
    {
        using var temp = new TempDirectory();
        string Identity(string bytes, string build) => AutomatedEvaluation.InputIdentity(Iteration(temp, bytes, build).Iteration);

        // dotnet pack is not reproducible, so a repacked build of the same sources has other bytes.
        Assert.Equal(Identity("one", "0.20.0+local.aaaaaaaaaaaa"), Identity("two", "0.20.0+local.aaaaaaaaaaaa"));
        Assert.NotEqual(Identity("one", "0.20.0+local.aaaaaaaaaaaa"), Identity("one", "0.20.0+local.bbbbbbbbbbbb"));
        Assert.NotEqual(Identity("one", "0.19.0"), Identity("two", "0.19.0"));
    }

    [Theory]
    [InlineData("none", "available")]
    [InlineData("intended", "resolved")]
    [InlineData("unreadable", "unobserved")]
    [InlineData("unreported", "unobserved")]
    public void Assess_ShouldKeepAvailabilityAndUseApart(string observed, string expected)
    {
        using var temp = new TempDirectory();
        var (iteration, manifest) = Iteration(temp, "bytes", "0.20.0+local.aaaaaaaaaaaa");
        Observe(iteration, manifest, "with_skill", observed);
        Observe(iteration, manifest, "without_skill", "none");

        Assert.Equal(expected, AgenticCliEvidence.Assess(iteration, manifest)["status"]!.ToString());
    }

    [Fact]
    public void Assess_ShouldRejectACandidateThatRanAnotherBuildOfTheSameVersion()
    {
        using var temp = new TempDirectory();
        var (iteration, manifest) = Iteration(temp, "bytes", "0.20.0+local.aaaaaaaaaaaa");
        Observe(iteration, manifest, "with_skill", "foreign");
        Observe(iteration, manifest, "without_skill", "none");

        var error = Assert.Throws<InvalidOperationException>(() => AgenticCliEvidence.Assess(iteration, manifest));

        Assert.Contains("instead of Codebelt.Agentic.Cli 0.20.0+local.aaaaaaaaaaaa", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Assess_ShouldAcceptAToolThatTheFixturePins()
    {
        using var temp = new TempDirectory();
        var (iteration, manifest) = Iteration(temp, "bytes", "0.20.0+local.aaaaaaaaaaaa");
        Observe(iteration, manifest, "with_skill", "foreign");
        Observe(iteration, manifest, "without_skill", "none");
        var run = EvalManifestPaths.GetRunRecords(iteration, manifest).Single(record => record.Configuration == "with_skill").RunManifestPath;
        var contract = EvalPaths.ReadJsonNode(run).AsObject();
        contract["inputFiles"] = new JsonArray(".config/dotnet-tools.json");
        EvalPaths.WriteJsonFile(run, contract);

        var assessment = AgenticCliEvidence.Assess(iteration, manifest);

        // It is no evidence about the intended build, and is not presented as such.
        Assert.Equal("available", assessment["status"]!.ToString());
        Assert.Contains(assessment["arms"]!.AsArray(), arm => arm!["status"]!.ToString() == "pinned_by_fixture");
    }

    [Theory]
    [InlineData("0.20.0+local.aaaaaaaaaaaa", true)]
    [InlineData("0.19.0", false)]
    public void Assess_ShouldRejectABaselineOnlyWhenItRanTheDevelopmentBuild(string build, bool rejected)
    {
        using var temp = new TempDirectory();
        var (iteration, manifest) = Iteration(temp, "bytes", build);
        Observe(iteration, manifest, "with_skill", "intended");
        Observe(iteration, manifest, "without_skill", "intended");

        if (rejected) Assert.Throws<InvalidOperationException>(() => AgenticCliEvidence.Assess(iteration, manifest));
        else Assert.Equal("resolved", AgenticCliEvidence.Assess(iteration, manifest)["status"]!.ToString());
    }

    [Theory]
    [InlineData("{}", "unrecorded")]
    [InlineData("""{"agentic_cli":{"required":false}}""", "not_required")]
    public void Assess_ShouldNameAPackageWithoutAnIntendedTool(string manifest, string expected) =>
        Assert.Equal(expected, AgenticCliEvidence.Assess("unused", JsonNode.Parse(manifest)!.AsObject())["status"]!.ToString());

    [Theory]
    [InlineData("intact", false)]
    [InlineData("candidate-changed", true)]
    [InlineData("candidate-missing", true)]
    [InlineData("baseline-received", true)]
    public void AssertStaged_ShouldVerifyAPreparedPackageBeforeAnySession(string state, bool rejected)
    {
        using var temp = new TempDirectory();
        var (iteration, manifest) = Iteration(temp, "bytes", "0.20.0+local.aaaaaaaaaaaa");
        var homes = EvalManifestPaths.GetRunRecords(iteration, manifest).ToDictionary(record => record.Configuration, record => Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "home"));
        var staged = Directory.GetFiles(Path.Combine(homes["with_skill"], "agentic-cli")).Single();
        if (state == "candidate-changed") File.AppendAllText(staged, "x");
        if (state == "candidate-missing") File.Delete(staged);
        if (state == "baseline-received") Directory.CreateDirectory(Path.Combine(homes["without_skill"], "agentic-cli"));

        if (rejected) Assert.Contains("No session was started", Assert.Throws<InvalidOperationException>(() => AgenticCliEvidence.AssertStaged(iteration, manifest)).Message, StringComparison.Ordinal);
        else AgenticCliEvidence.AssertStaged(iteration, manifest);
    }

    private static string Text(AgenticCliPackage package, string name) => package.Record[name]!.ToString();

    private static ToolInstallation Acquired(string build) => new(build, ToolOrigin.PackageCache);

    private static (string Directory, string Package) Acquire(TempDirectory temp, string version, string content, string cache = "packages")
    {
        var root = temp.File($"{cache}/codebelt.agentic.cli/{version}");
        var directory = Directory.CreateDirectory(Path.Combine(root, "tools", "net10.0", "any")).FullName;
        var package = Path.Combine(root, $"codebelt.agentic.cli.{version}.nupkg");
        File.WriteAllText(package, content);
        return (directory + Path.DirectorySeparatorChar, package);
    }

    private static string Skill(string parent)
    {
        var skill = Directory.CreateDirectory(Path.Combine(parent, "label")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: label\n---\nRun `dnx Codebelt.Agentic.Cli --yes -- --version`.");
        return skill;
    }

    private static string Checkout(string root)
    {
        var project = Path.Combine(root, AgenticCliVersion.Project);
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        return root;
    }

    /// <summary>A two-arm iteration with the staged tool and its manifest record, and no execution.</summary>
    private static (string Iteration, JsonObject Manifest) Iteration(TempDirectory temp, string bytes, string build)
    {
        var iteration = Directory.CreateDirectory(temp.File($"iteration-{Guid.NewGuid():N}")).FullName;
        var source = Path.Combine(iteration, $"Codebelt.Agentic.Cli.{build.Split('+')[0]}.nupkg");
        File.WriteAllText(source, bytes);
        using var package = new AgenticCliPackage(null, source, build, AgenticCliSource.Checkout);
        var runs = new JsonObject();
        foreach (var configuration in new[] { "with_skill", "without_skill" })
        {
            var run = Directory.CreateDirectory(Path.Combine(iteration, "case", configuration)).FullName;
            EvalPaths.WriteJsonFile(Path.Combine(run, "run.json"), new JsonObject { ["evalId"] = 1, ["evalName"] = "case", ["mode"] = configuration, ["inputFiles"] = new JsonArray() });
            EvalPaths.WriteJsonFile(Path.Combine(iteration, "case", "results", $"{configuration}.result.json"), new JsonObject());
            if (configuration == "with_skill") package.Stage(Path.Combine(run, "home"));
            runs[configuration] = new JsonObject
            {
                ["mode"] = configuration, ["run_manifest"] = $"case/{configuration}/run.json",
                ["execution_result"] = $"case/results/{configuration}.execution-result.json", ["result"] = $"case/results/{configuration}.result.json",
            };
        }

        File.Delete(source);
        EvalPaths.WriteJsonFile(Path.Combine(iteration, "case", "eval-metadata.json"), new JsonObject { ["eval_id"] = 1 });
        EvalPaths.WriteJsonFile(Path.Combine(iteration, "execution-profile.json"), new JsonObject());
        Directory.CreateDirectory(Path.Combine(iteration, "tools"));
        var manifest = new JsonObject
        {
            ["schema"] = EvalSchemas.Package, ["skill_name"] = "label", ["iteration"] = 1, ["configurations"] = new JsonArray("with_skill", "without_skill"), [AgenticCliEvidence.Key] = package.Record.DeepClone(),
            ["evals"] = new JsonArray(new JsonObject { ["eval_id"] = 1, ["eval_name"] = "case", ["directory"] = "case", ["metadata"] = "case/eval-metadata.json", ["runs"] = runs }),
        };
        EvalPaths.WriteJsonFile(Path.Combine(iteration, "manifest.json"), manifest);
        return (iteration, manifest);
    }

    private static void Observe(string iteration, JsonObject manifest, string configuration, string observed)
    {
        var sha = observed == "foreign" ? new string('0', 64) : manifest[AgenticCliEvidence.Key]!["sha256"]!.ToString();
        var evidence = observed switch
        {
            "unreported" => null,
            "unreadable" => new JsonObject { ["packages"] = null },
            "none" => new JsonObject { ["packages"] = new JsonArray() },
            _ => new JsonObject { ["packages"] = new JsonArray(new JsonObject { ["version"] = "0.20.0", ["sha256"] = sha }) },
        };
        var record = EvalManifestPaths.GetRunRecords(iteration, manifest).Single(run => run.Configuration == configuration);
        EvalPaths.WriteJsonFile(record.ExecutionResultPath, new JsonObject { ["evidence"] = new JsonObject { [AgenticCliEvidence.Key] = evidence } });
    }
}
