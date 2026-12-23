using System.Globalization;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Starts this test host directly, as a contributor or an agent does for one class, and reads the parallelism xUnit
/// reports. Compiled into each test host, so each one proves its own entry point. The filter matches no test.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class TestHostTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Main_ShouldLimitParallelismToTheHostBudgetWithoutAnyPreparation() =>
        Assert.Equal(ResourceBudget.HostWorkers, await StartedThreadsAsync(string.Empty));

    [Fact]
    public async Task Main_ShouldKeepAnExplicitOverrideAndPreferTheSwitchOverTheVariable()
    {
        var beyondBudget = ResourceBudget.HostWorkers + 3;

        Assert.Equal(beyondBudget, await StartedThreadsAsync(beyondBudget.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(beyondBudget + 1, await StartedThreadsAsync("1", "--max-threads", (beyondBudget + 1).ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(2, await StartedThreadsAsync("1", "-max-threads", "2"));
    }

    private async Task<int> StartedThreadsAsync(string variable, params string[] arguments)
    {
        var host = Path.Combine(AppContext.BaseDirectory, typeof(TestHostTest).Assembly.GetName().Name + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
        var lines = new List<string>();
        await ChildProcess.RunAsync(
            new ChildProcessRequest(host, ["--filter-class", "No.Such.Test", "--xunit-info", "--xunit-diagnostics", "on", .. arguments], AppContext.BaseDirectory,
                new Dictionary<string, string> { [ResourceBudget.MaxTestThreadsEnvironmentVariable] = variable }, TimeSpan.FromMinutes(2)),
            (line, _) =>
            {
                lock (lines)
                {
                    lines.Add(line);
                }
            }, null, TestContext.Current.CancellationToken);
        var text = string.Join(Environment.NewLine, lines);
        TestOutput.WriteLine(text);
        return int.Parse(Assert.Single(Threads().Matches(text)).Groups["count"].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\[(?<count>\d+) threads?\]")]
    private static partial Regex Threads();
}
