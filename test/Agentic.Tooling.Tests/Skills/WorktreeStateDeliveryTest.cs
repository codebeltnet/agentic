using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.WorktreeStateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The worktree-state verifier follows contributions through real merges: incremental delivery and cleanup, divergence and
/// reconciliation, semantic regressions that Git cannot see, and integration that ancestry cannot prove.
/// </summary>
[Trait("Category", "Integration")]
public class WorktreeStateDeliveryTest : Test
{
    public WorktreeStateDeliveryTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task NativeDelivery_ShouldIntegrateIndependentContributionsAndCleanUpOnlyTheirResources()
    {
        using var f = await CreateAsync();
        var unrelated = await f.Add("unrelated", "unrelated worktree", "trunk");
        var one = await f.Add("agent/one", "one");
        var two = await f.Add("agent/two", "two");
        var defaultTip = await f.Ref("trunk");
        var unrelatedTip = await f.Ref("unrelated");
        await f.Change(one, "one.txt", "one");
        await f.Change(two, "two.txt", "two");
        var before = await f.Inspect("agent/one", "agent/two");
        Assert.True(Source(before, 0).GetProperty("state").GetProperty("clean").GetBoolean(), "first source is clean");
        Assert.False(InTarget(Source(before, 1)), "second source initially unintegrated");
        await f.Merge("agent/one", "--ff-only");
        await f.Merge("agent/two", "--no-ff");
        Assert.Equal("one", File.ReadAllText(Path.Combine(f.Target, "one.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(f.Target, "two.txt")));
        foreach (var (branch, path) in new[] { ("agent/one", one), ("agent/two", two) })
        {
            var source = await f.Ref(branch);
            Assert.True(InTarget(Source(await f.Inspect(branch))), "reinvocation sees the existing integration");
            await f.Gate(branch, path, source);
            await f.Git(f.Target, "worktree", "remove", "--", path);
            await f.Gate(branch, "-", source);
            await f.Git(f.Target, "branch", "-d", "--", branch);
            Assert.Equal("unresolved", Source(await f.Inspect(branch)).GetProperty("resolution").GetString());
        }

        Assert.Equal(defaultTip, await f.Ref("trunk"));
        Assert.Equal(unrelatedTip, await f.Ref("unrelated"));
        Assert.True(Directory.Exists(unrelated), "unrelated worktree preserved");
    }

    [Fact]
    public async Task Divergence_ShouldMeasureAgainstTheCommonBaseAndExposeATextualConflict()
    {
        using var f = await CreateAsync();
        var api = await f.Add("agent/api", "api");
        await f.Change(api, "contract.txt", "base\napi=v2\n");
        var consumer = await f.Add("agent/consumer", "consumer", "agent/api");
        await f.Change(consumer, "consumer.txt", "requires api=v2\n");
        var baseTip = await f.Ref("trunk");
        Assert.Equal(0, (await f.Git(f.Target, "merge-base", "--is-ancestor", await f.Ref("agent/api"), await f.Ref("agent/consumer"))).Code);
        for (var index = 0; index < 5; index++)
        {
            await f.Change(f.Target, $"target-{index}.txt", $"change {index}");
        }

        await f.Change(f.Target, "contract.txt", "base\nroute=local\n");
        var apiState = Source(await f.Inspect("agent/api")).GetProperty("comparison");
        Assert.True(apiState.GetProperty("targetOnly").GetInt32() >= 5, "divergence counts the target-only commits");
        Assert.Equal(baseTip, apiState.GetProperty("mergeBases")[0].GetString());
        var conflict = await f.TryGit(f.Target, "merge", "--no-ff", "--no-edit", "agent/api");
        Assert.Equal(1, conflict.Code);
        var state = (await f.Inspect("agent/api")).GetProperty("targetState");
        Assert.True(Has(state.GetProperty("operations"), "MERGE_HEAD"), "the merge operation is visible");
        Assert.StartsWith("u ", state.GetProperty("status")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal("base", (await f.Git(f.Target, "show", ":1:contract.txt")).Line);
        await f.Change(f.Target, "contract.txt", "base\nroute=local\napi=v2\n");
        await f.Merge("agent/consumer", "--no-ff");
        var contract = File.ReadAllText(Path.Combine(f.Target, "contract.txt"));
        Assert.Contains("route=local\n", contract, StringComparison.Ordinal);
        Assert.Contains("api=v2\n", contract, StringComparison.Ordinal);
        await f.Gate("agent/api", api, await f.Ref("agent/api"));
        await f.Gate("agent/consumer", consumer, await f.Ref("agent/consumer"));
    }

    [Fact]
    public async Task SemanticRegression_ShouldBlockCleanupWhenCleanMergesFailTheCombinedBehavior()
    {
        using var f = await CreateAsync();
        var server = await f.Add("agent/server", "server");
        var client = await f.Add("agent/client", "client");
        await f.Change(server, "ports.txt", "8443");
        await f.Change(client, "client.txt", "443");
        Assert.True(RequestAccepted(server) && RequestAccepted(client), "both isolated changes pass the connection check");
        await f.Merge("agent/server", "--ff-only");
        await f.Merge("agent/client", "--no-ff");
        Assert.True(InTarget(Source(await f.Inspect("agent/client"))), "the client is merged");
        Assert.False(RequestAccepted(f.Target), "clean merged history still fails combined connection behavior");
        await f.Gate("agent/client", client, await f.Ref("agent/client"), "validated-target-changed", validated: await f.Ref("trunk"));
        Assert.True(Directory.Exists(server) && Directory.Exists(client), "failed acceptance retains both sources");

        static bool RequestAccepted(string path)
        {
            var served = File.ReadAllText(Path.Combine(path, "ports.txt")).Split(',').Select(port => int.Parse(port, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
            var endpoint = File.ReadAllText(Path.Combine(path, "client.txt"));
            var route = endpoint == "auto" ? served.Max() : int.Parse(endpoint, System.Globalization.CultureInfo.InvariantCulture);
            return served.Contains(route);
        }
    }

    [Fact]
    public async Task NonAncestry_ShouldReportPartialIntegrationAndRefuseCleanupOfASquashedSource()
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/squash", "squash");
        await f.Change(source, "first.txt", "first");
        await f.Merge("agent/squash", "--ff-only");
        var integrated = await f.Ref("agent/squash");
        await f.Change(source, "second.txt", "second");
        var final = await f.Ref("agent/squash");
        await f.Gate("agent/squash", source, integrated, "integrated-source-changed-or-missing");
        var state = Source(await f.Inspect("agent/squash"));
        Assert.False(InTarget(state), "partial integration is not integration");
        Assert.Equal(1, state.GetProperty("comparison").GetProperty("sourceOnly").GetInt32());
        await f.Git(f.Target, "merge", "--squash", final);
        await f.Git(f.Target, "commit", "-m", "squash outstanding contribution");
        Assert.Empty((await f.Git(f.Target, "diff", "--name-only", final, "HEAD")).Output);
        await f.Gate("agent/squash", source, final, "source-ancestry-unproven");
        Assert.NotEqual(0, (await f.TryGit(f.Target, "branch", "-d", "--", "agent/squash")).Code);
        Assert.True(Directory.Exists(source), "ordinary branch deletion cannot bypass safety");
    }
}
