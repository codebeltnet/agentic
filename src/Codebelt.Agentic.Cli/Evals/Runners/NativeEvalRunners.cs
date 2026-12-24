using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>The inputs of one <c>preflight</c> or <c>execute</c> command.</summary>
internal sealed record RunnerInvocation(string RunPath, string ProfilePath, string? Scenario = null);

/// <summary>A runner command that ends with a specific exit status and diagnostic instead of a JSON document.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3871:Exception types should be \"public\"", Justification = "Internal CLI control-flow exception handled within the executable assembly; not part of a public API.")]
internal sealed class RunnerExitException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// An Eval Runner compiled into the package-local eval runner. A package starts it as
/// <c>dotnet cli/eval-runner.dll runner &lt;name&gt; describe|preflight|execute</c>; package integrity checks call
/// <see cref="DescribeAsync"/> in process. Each command writes one JSON document and never starts a model in
/// <c>describe</c> or <c>preflight</c>.
/// </summary>
internal abstract class NativeEvalRunner
{
    public abstract string Name { get; }

    /// <summary>Whether preparation offers the runner as a harness selection; conformance fixtures are not offered.</summary>
    public virtual bool Selectable => true;

    /// <summary>Whether the runner starts a model session; the deterministic conformance runners never do.</summary>
    public virtual bool StartsModel => true;

    public abstract Task<JsonObject> DescribeAsync(CancellationToken cancellationToken);

    public abstract Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken);

    /// <summary>Runs one worker or grader arm. Every model session starts here, so an unauthorized profile is refused first.</summary>
    public async Task<JsonObject> ExecuteAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        EvalProfilePolicy.AssertExecutable(invocation.ProfilePath);
        return await ExecuteArmAsync(invocation, cancellationToken).ConfigureAwait(false);
    }

    protected abstract Task<JsonObject> ExecuteArmAsync(RunnerInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>The runners the package-local eval runner carries.</summary>
internal static class NativeEvalRunners
{
    /// <summary>The package-relative path of the shipped eval runner that hosts every native runner.</summary>
    public const string CliRelativePath = "cli/eval-runner.dll";

    private static readonly NativeEvalRunner[] All = [new ClaudeEvalRunner(), new CodexEvalRunner(), new OpenCodeEvalRunner(), new FakeEvalRunner(), new FixtureRunner()];

    public static IReadOnlyList<string> SelectableNames { get; } =
        All.Where(runner => runner.Selectable).Select(runner => runner.Name).Order(StringComparer.Ordinal).ToArray();

    public static NativeEvalRunner? Find(string name) =>
        All.FirstOrDefault(runner => string.Equals(runner.Name, name, StringComparison.Ordinal));
}

/// <summary>Locates the .NET host that starts the package-local eval runner.</summary>
internal static class DotnetHost
{
    /// <summary>
    /// The .NET host may be installed without being on PATH for a headless orchestrator, so the package-local eval runner
    /// is started by an absolute host path whenever one can be found: the current host, PATH, then the documented roots.
    /// </summary>
    public static string Resolve()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var current = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(current) && string.Equals(Path.GetFileName(current), executable, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        var onPath = RunnerEnvironment.ResolveExternalCommand("dotnet");
        if (onPath is not null && onPath.Prefix.Count == 0)
        {
            return onPath.FileName;
        }

        var candidates = new List<string>();
        var hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath)) candidates.Add(hostPath);
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
        {
            var root = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(root)) candidates.Add(Path.Combine(root, executable));
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
            if (!string.IsNullOrWhiteSpace(programFiles)) candidates.Add(Path.Combine(programFiles, "dotnet", executable));
            var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(localAppData)) candidates.Add(Path.Combine(localAppData, "Microsoft", "dotnet", executable));
        }
        else
        {
            candidates.AddRange(["/usr/share/dotnet/dotnet", "/usr/lib/dotnet/dotnet", "/usr/local/share/dotnet/dotnet", "/opt/dotnet/dotnet"]);
            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home)) candidates.Add(Path.Combine(home, ".dotnet", "dotnet"));
        }

        return candidates.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("The eval runner could not locate the .NET host (dotnet) from PATH, DOTNET_HOST_PATH, DOTNET_ROOT, or a standard installation directory.");
    }
}

/// <summary>The deterministic conformance fake (<see cref="FakeRunner"/>) as a native runner.</summary>
internal sealed class FakeEvalRunner : NativeEvalRunner
{
    public override string Name => "fake";

    public override bool StartsModel => false;

    public override Task<JsonObject> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult(FakeRunner.Describe());

    public override Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken) =>
        Task.FromResult(FakeRunner.Preflight(
            RunnerContracts.ResolveRunContract(invocation.RunPath),
            RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath),
            invocation.Scenario));

    protected override Task<JsonObject> ExecuteArmAsync(RunnerInvocation invocation, CancellationToken cancellationToken) =>
        Task.FromResult(FakeRunner.Execute(
            RunnerContracts.ResolveRunContract(invocation.RunPath),
            RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath),
            invocation.Scenario));
}
