using System.Text.Json.Serialization;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed class Diagnostic
{
    public Diagnostic(string code, string? path, string? @namespace, string message, string? uid = null, string? symbol = null)
    {
        Code = code;
        Path = path;
        Namespace = @namespace;
        Message = message;
        Uid = uid;
        Symbol = symbol;
    }

    [JsonPropertyName("code")] public string Code { get; }
    [JsonPropertyName("path")] public string? Path { get; }
    [JsonPropertyName("namespace")] public string? Namespace { get; }
    [JsonPropertyName("message")] public string Message { get; }
    [JsonPropertyName("uid")] public string? Uid { get; }
    [JsonPropertyName("symbol")] public string? Symbol { get; }
}

internal sealed class Summary
{
    public string? CompletionState { get; set; }
    public bool CanClaimCompletion { get; set; }
    public bool FullVerificationRan { get; set; }
    public int RemainingWorkItems { get; set; }
    public Dictionary<string, int> RemainingDiagnosticsByCode { get; set; } = new();
    public Dictionary<string, int> WarningDiagnosticsByCode { get; set; } = new();
    public List<string> RemainingGates { get; set; } = new();
    public ExecutionSummary Execution { get; set; } = new();
    public string? ValidationMode { get; set; }
    public string? ApiModelSource { get; set; }
    public string? FrameworkScope { get; set; }
    public string? RequestedFramework { get; set; }
    public List<string>? DiscoveredFrameworks { get; set; }
    public List<string>? OmittedFrameworks { get; set; }
    public bool DeterministicGatesPassed { get; set; }
    public string Operation { get; set; } = "validate";
    public bool BehaviorReviewRequired { get; set; }
    public int? ExamplesInScope { get; set; }
    public int? ExamplesReviewed { get; set; }
    public int? ExamplesBehaviorVerified { get; set; }
    public int? ExamplesSourceReviewedOnly { get; set; }
    public int? ExamplesUnreviewed { get; set; }
    public int? BehavioralFindingsRemaining { get; set; }
    public int? BehavioralEvidenceMissing { get; set; }
    public int? BehavioralEvidenceStale { get; set; }
    public string RunMode { get; set; } = "full";
    public string? ScopeState { get; set; }
    public List<string>? SelectedUids { get; set; }
    public long? Seed { get; set; }
    public int PublicNamespaces { get; set; }
    public int NamespacePagesValidated { get; set; }
    public int RequiredExampleTargets { get; set; }
    public int RequiredExamples { get; set; }
    public int ExtensionMethods { get; set; }
    public int SamplesCompiled { get; set; }
    public int SamplesSkipped { get; set; }
    public int PreExistingApprovedSkipMarkers { get; set; }
    public int NewlyIntroducedSkipMarkers { get; set; }
    public int UnapprovedSkipMarkers { get; set; }
    public int InterimArtifacts { get; set; }
    public int GeneratedMetadataFilesRemoved { get; set; }
    public int GeneratedOutputDirectoriesRemoved { get; set; }
    public int DocfxBuildsVerified { get; set; }
    public int Errors { get; set; }
    public int Warnings { get; set; }
    public Dictionary<string, int> Processes { get; set; } = new();
    public List<PhaseTiming> Phases { get; set; } = new();
}

internal sealed class ExecutionSummary
{
    public string Profile { get; set; } = "conservative";
    public int LogicalProcessors { get; set; }
    public long AvailableMemoryBytes { get; set; }
    public int BuildParallelism { get; set; }
    public int SampleParallelism { get; set; }
    public int ProcessTimeoutMinutes { get; set; }
    public bool ConcurrentDocfxVerification { get; set; }
}

internal sealed class PhaseTiming
{
    public PhaseTiming(string name, double seconds, string? detail = null)
    {
        Name = name;
        Seconds = seconds;
        Detail = detail;
    }

    [JsonPropertyName("name")] public string Name { get; }
    [JsonPropertyName("seconds")] public double Seconds { get; }
    [JsonPropertyName("detail")] public string? Detail { get; }
}

internal sealed class Report
{
    public string Script { get; set; } = string.Empty;
    public string RepoRoot { get; set; } = string.Empty;
    public string? DocfxPath { get; set; }
    public string? SkipAllowlistPath { get; set; }
    public string? AssessmentQueuePath { get; set; }
    public string? ProjectManifestPath { get; set; }
    public string? ResumedProjectManifestPath { get; set; }
    public string? ReviewReportPath { get; set; }
    public string? BehavioralLedgerPath { get; set; }
    internal bool BehavioralBlockersExhausted { get; set; }
    public string? Status { get; set; }
    public NextActionReport? NextAction { get; set; }
    public List<string>? OmittedFromOutput { get; set; }
    public Summary Summary { get; set; } = new();
    public ScopeReport? Scope { get; set; }
    public List<Diagnostic> Errors { get; set; } = new();
    public List<Diagnostic> Warnings { get; set; } = new();
    public List<SkipMarkerReport> SkipMarkers { get; set; } = new();
    public List<string> PackageIds { get; set; } = new();
    public List<string> ExampleSearchSnippets { get; set; } = new();
    public List<TargetConsumerApiReport>? ConsumerApiCandidates { get; set; }
}

internal sealed record NextActionReport(string State, bool StopAllowed, string Instruction, string? Command);

internal sealed class TargetConsumerApiReport
{
    public string Uid { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? OwningPackage { get; set; }
    public List<ConsumerApiCandidateReport> Candidates { get; set; } = new();
}

internal sealed class ConsumerApiCandidateReport
{
    public string MethodIdentity { get; set; } = string.Empty;
    public string DeclaringType { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string MethodName { get; set; } = string.Empty;
    public bool IsExtensionMethod { get; set; }
    public string? ExtendedType { get; set; }
    public string OwningPackage { get; set; } = string.Empty;
    public string OwningProject { get; set; } = string.Empty;
    public string SourceLocation { get; set; } = string.Empty;
    public string RelationshipScope { get; set; } = string.Empty;
    public string RelationshipKind { get; set; } = string.Empty;
    public bool IndirectUsageEligible { get; set; }
    public string? RelatedSymbol { get; set; }
    public string Evidence { get; set; } = string.Empty;
}

internal sealed class SkipMarkerReport
{
    public string DiagnosticCode { get; set; } = "SAMPLE_COMPILE_FAILED";
    public string FilePath { get; set; } = string.Empty;
    public string? Uid { get; set; }
    public string? Symbol { get; set; }
    public string MarkerText { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public bool Approved { get; set; }
    public bool ExistedBeforeRun { get; set; }
    public string? Approval { get; set; }
    public string? Lifetime { get; set; }
}

internal sealed class ScopeReport
{
    public string Mode { get; set; } = "full";
    public string? ScopeKind { get; set; }
    public long? Seed { get; set; }
    public string? ScopeState { get; set; }
    public List<MetadataGroupReport> MetadataGroups { get; set; } = new();
    public List<string> SelectedProjects { get; set; } = new();
    public List<string>? SelectedUids { get; set; }
    public List<string>? SelectedExamples { get; set; }
    public SharedValidationScopeReport? SharedValidation { get; set; }
    public List<SkippedProjectReport> SkippedProjects { get; set; } = new();
    public List<PacketReport> Packets { get; set; } = new();
    public GitStateReport Dirty { get; set; } = new();
    public List<SkippedFamilyReport> SkippedFamilies { get; set; } = new();
    public string? ReproduceCommand { get; set; }
    public string? ResumeCommand { get; set; }
}

internal sealed class SharedValidationScopeReport
{
    public string ApiDiscovery { get; set; } = "repository";
    public string DependencyBuild { get; set; } = "none";
    public string DocfxCrossReferenceValidation { get; set; } = "markdown-xref-only";
    public string SampleCompilation { get; set; } = "none";
    public string BehavioralReview { get; set; } = "none";
}

internal sealed class MetadataGroupReport
{
    public string Id { get; set; } = string.Empty;
    public int MetadataIndex { get; set; }
    public string Dest { get; set; } = string.Empty;
    public List<string> Projects { get; set; } = new();
    public string? SelectedProject { get; set; }
}

internal sealed class SkippedProjectReport
{
    public string Project { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public List<string> ConflictingPaths { get; set; } = new();
}

internal sealed class PacketReport
{
    public string Project { get; set; } = string.Empty;
    public string AssemblyName { get; set; } = string.Empty;
    public string? PackageId { get; set; }
    public List<string> MetadataGroups { get; set; } = new();
    public List<string> Namespaces { get; set; } = new();
    public List<string> SharedNamespaces { get; set; } = new();
    public int TypeTargets { get; set; }
    public int ExtensionTargets { get; set; }
    public List<string> OverwritePaths { get; set; } = new();
    public List<string> ReviewPaths { get; set; } = new();
    public List<string> DirtyRelatedPaths { get; set; } = new();
    public bool Dirty { get; set; }
    public bool Selected { get; set; }
    public Dictionary<string, int> DiagnosticCounts { get; set; } = new();
}

internal sealed class GitStateReport
{
    public bool Available { get; set; }
    public List<string> Staged { get; set; } = new();
    public List<string> Unstaged { get; set; } = new();
    public List<string> Renamed { get; set; } = new();
    public List<string> Deleted { get; set; } = new();
    public List<string> Untracked { get; set; } = new();
}

internal sealed class SkippedFamilyReport
{
    public string FamilyId { get; set; } = string.Empty;
    public string NamespaceUid { get; set; } = string.Empty;
    public string AnchorUid { get; set; } = string.Empty;
    public List<string> CoveredUids { get; set; } = new();
    public string Rationale { get; set; } = string.Empty;
    public bool Valid { get; set; }
}
