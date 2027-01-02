namespace Agentic.Evals;

/// <summary>
/// Authoritative schema identifiers and timeout allowances shared across eval preparation, runner core,
/// freeze/integrity verification, grading, and reporting.
/// </summary>
internal static class EvalSchemas
{
    public const string Package = "codebeltnet/agentic/eval-package/3";
    public const string Metadata = "codebeltnet/agentic/eval-metadata/2";
    public const string PortableResult = "codebeltnet/agentic/eval-result/2";
    public const string Run = "codebeltnet/agentic/eval-run/1";
    public const string ExecutionProfile = "codebeltnet/agentic/eval-execution-profile/1";
    public const string ExecutionResult = "codebeltnet/agentic/eval-execution-result/1";
    public const string NativeWorkerResult = "codebeltnet/agentic/eval-native-worker-result/1";
    public const string NativeWorkerRecord = "codebeltnet/agentic/eval-native-worker-record/1";
    public const string Protocol = "codebeltnet/agentic/eval-runner-protocol/1";
    public const string Descriptor = "codebeltnet/agentic/eval-runner-descriptor/1";
    public const string Preflight = "codebeltnet/agentic/eval-runner-preflight/1";
    public const string OrchestrationPlan = "codebeltnet/agentic/eval-orchestration-plan/1";
    public const string Interaction = "codebeltnet/agentic/eval-interaction/1";
    public const string ExecutionFreeze = "codebeltnet/agentic/eval-execution-freeze/1";
    public const string Grading = "codebeltnet/agentic/eval-grading/1";
    public const string GradingDecision = "codebeltnet/agentic/eval-grading-decision/1";
    public const string EvaluationInput = "codebeltnet/agentic/eval-input/1";
    public const string PackageTreeIntegrity = "codebeltnet/agentic/package-tree-integrity/1";
    public const string RunnerResolution = "codebeltnet/agentic/eval-runner-resolution/1";
    public const string ResultBridge = "codebeltnet/agentic/eval-result-bridge/1";
    public const string ManifestBridge = "codebeltnet/agentic/eval-manifest-bridge/1";
    public const string GradingApplication = "codebeltnet/agentic/eval-grading-application/1";
    public const string Finalization = "codebeltnet/agentic/eval-finalization/1";

    public const int PreflightTimeoutSeconds = 120;
    public const int ReadinessTimeoutSeconds = 85;
    public const int ClaudeSessionPurgeTimeoutSeconds = 60;
    public const int CodexExecutionStartupAllowanceSeconds = PreflightTimeoutSeconds + 30 + ReadinessTimeoutSeconds; // 235
    public const int ClaudeExecutionOverheadAllowanceSeconds = PreflightTimeoutSeconds + ClaudeSessionPurgeTimeoutSeconds + 30; // 210

    public static int GetExecutionOverheadAllowanceSeconds(string runner, bool hasPrerequisites) =>
        runner.ToLowerInvariant() switch
        {
            "codex" => CodexExecutionStartupAllowanceSeconds + (hasPrerequisites ? ReadinessTimeoutSeconds : 0),
            "claude" => ClaudeExecutionOverheadAllowanceSeconds + (hasPrerequisites ? ReadinessTimeoutSeconds : 0),
            "opencode" => hasPrerequisites ? PreflightTimeoutSeconds + ReadinessTimeoutSeconds : 0,
            _ => 0,
        };
}
