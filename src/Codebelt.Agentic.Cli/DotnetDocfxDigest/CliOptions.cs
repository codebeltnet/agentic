namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal enum ExitCode
{
    Success = 0,
    ValidationFailed = 1,
    InvalidArguments = 2,
    RepoRootMissing = 3,
    DocfxConfigMissing = 4,
    BuildFailed = 5,
    PublicApiDiscoveryFailed = 6,
    SampleCompilationFailed = 7,
    InternalError = 8
}

internal sealed class Options
{
    public bool RunActionInventory { get; set; }
    public string? RepoRoot { get; set; }
    public string? DocfxPath { get; set; }
    public string Configuration { get; set; } = "Release";
    public string? Framework { get; set; }
    public bool FrameworkExplicitlySpecified { get; set; }
    public bool FrameworkFromDocfxDefault { get; set; }
    public string? AssessmentQueuePath { get; set; }
    public bool ValidateSamples { get; set; }
    public bool ChangedOnly { get; set; }
    public bool VerifyDocfxBuild { get; set; }
    public bool SearchExamples { get; set; }
    public bool BuildApiModel { get; set; }
    public bool CleanGeneratedMetadata { get; set; }
    public bool Json { get; set; }
    public bool Help { get; set; }
    public int? SampleParallelism { get; set; }
    public int? BuildParallelism { get; set; }
    public int? ProcessTimeoutMinutes { get; set; }
    public bool QuietProgress { get; set; }
    public string? ProgressFilePath { get; set; }
    public string? ExecutionProfile { get; set; }
    public string SampleReferenceMode { get; set; } = "project";
    public List<string> ProjectHints { get; } = new();
    public List<string> UidSelectors { get; } = new();
    public bool DryRun { get; set; }
    public long? Seed { get; set; }
    public string? ProjectManifestPath { get; set; }
    public string? ResumeProjectManifestPath { get; set; }
    public string? ReviewReportPath { get; set; }
    public string Operation { get; set; } = "validate";
    public bool OperationExplicitlySpecified { get; set; }
    public string? InitBehavioralLedgerPath { get; set; }
    public string? BehavioralLedgerPath { get; set; }
    public bool NextPacket { get; set; }
    public string? RecordReviewsPath { get; set; }
    public int? PacketSize { get; set; }
    public bool RetryBlocked { get; set; }
    public string? ConsumerApisExampleId { get; set; }
    public bool WorkQueueRequested => NextPacket || RecordReviewsPath is not null || ConsumerApisExampleId is not null;
    public bool RequiresBehavioralReview =>
        Operation is "audit" or "repair" or "repair-csrun" ||
        !string.IsNullOrWhiteSpace(InitBehavioralLedgerPath) ||
        !string.IsNullOrWhiteSpace(BehavioralLedgerPath);
    public bool CsrunRequested => string.Equals(Operation, "repair-csrun", StringComparison.OrdinalIgnoreCase);
    public string? WriteOverwriteRequestPath { get; set; }
}

internal static class DocfxCliOptions
{
    public static bool TryParse(string[] args, out Options options, out string error, out bool wantHelp)
    {
        options = new Options();
        error = string.Empty;
        wantHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    options.Help = true;
                    wantHelp = true;
                    return true;
                case "--repo-root":
                    if (!Next(args, ref i, out var rr)) { error = "--repo-root requires a path."; return false; }
                    options.RepoRoot = rr;
                    break;
                case "--run-action-inventory":
                    options.RunActionInventory = true;
                    break;
                case "--docfx":
                    if (!Next(args, ref i, out var dx)) { error = "--docfx requires a path."; return false; }
                    options.DocfxPath = dx;
                    break;
                case "--configuration":
                    if (!Next(args, ref i, out var cfg)) { error = "--configuration requires a name."; return false; }
                    options.Configuration = cfg;
                    break;
                case "--framework":
                    if (!Next(args, ref i, out var fw)) { error = "--framework requires a TFM."; return false; }
                    options.Framework = fw;
                    options.FrameworkExplicitlySpecified = true;
                    break;
                case "--validate-samples":
                    options.ValidateSamples = true;
                    break;
                case "--no-validate-samples":
                    options.ValidateSamples = false;
                    break;
                case "--changed-only":
                    options.ChangedOnly = true;
                    break;
                case "--verify-docfx-build":
                    options.VerifyDocfxBuild = true;
                    break;
                case "--assessment-queue":
                    if (!Next(args, ref i, out var rp)) { error = "--assessment-queue requires a path."; return false; }
                    options.AssessmentQueuePath = rp;
                    break;
                case "--search-examples":
                    options.SearchExamples = true;
                    break;
                case "--build-api-model":
                case "--strict-api-discovery":
                    options.BuildApiModel = true;
                    break;
                case "--sample-reference-mode":
                    if (!Next(args, ref i, out var srm)) { error = "--sample-reference-mode requires 'project' or 'package'."; return false; }
                    if (!IsValidSampleReferenceMode(srm)) { error = "--sample-reference-mode must be 'project' or 'package'."; return false; }
                    options.SampleReferenceMode = srm.ToLowerInvariant();
                    break;
                case "--sample-parallelism":
                    if (!Next(args, ref i, out var sp)) { error = "--sample-parallelism requires a count."; return false; }
                    if (!int.TryParse(sp, out var spv) || spv < 1) { error = "--sample-parallelism must be a positive integer."; return false; }
                    options.SampleParallelism = spv;
                    break;
                case "--build-parallelism":
                    if (!Next(args, ref i, out var bp)) { error = "--build-parallelism requires a count."; return false; }
                    if (!int.TryParse(bp, out var bpv) || bpv < 1) { error = "--build-parallelism must be a positive integer."; return false; }
                    options.BuildParallelism = bpv;
                    break;
                case "--process-timeout-minutes":
                    if (!Next(args, ref i, out var pt)) { error = "--process-timeout-minutes requires a count."; return false; }
                    if (!int.TryParse(pt, out var ptv) || ptv < 1 || ptv > 180) { error = "--process-timeout-minutes must be between 1 and 180."; return false; }
                    options.ProcessTimeoutMinutes = ptv;
                    break;
                case "--quiet":
                case "--no-heartbeat":
                    options.QuietProgress = true;
                    break;
                case "--progress-file":
                    if (!Next(args, ref i, out var pf)) { error = "--progress-file requires a path."; return false; }
                    options.ProgressFilePath = pf;
                    break;
                case "--execution-profile":
                    if (!Next(args, ref i, out var ep)) { error = "--execution-profile requires auto, conservative, or high-capacity."; return false; }
                    if (!IsValidExecutionProfile(ep)) { error = "--execution-profile must be auto, conservative, or high-capacity."; return false; }
                    options.ExecutionProfile = ep.ToLowerInvariant();
                    break;
                case "--clean-generated-metadata":
                    options.CleanGeneratedMetadata = true;
                    break;
                case "--no-clean-generated-metadata":
                    options.CleanGeneratedMetadata = false;
                    break;
                case "--project":
                    if (!Next(args, ref i, out var ph)) { error = "--project requires a project hint."; return false; }
                    options.ProjectHints.Add(ph);
                    break;
                case "--uid":
                    if (!Next(args, ref i, out var uidSel)) { error = "--uid requires a DocFX UID or <uid>#<ordinal> selector."; return false; }
                    options.UidSelectors.Add(uidSel);
                    break;
                case "--dry-run":
                    options.DryRun = true;
                    break;
                case "--seed":
                    if (!Next(args, ref i, out var sd)) { error = "--seed requires an integer."; return false; }
                    if (!long.TryParse(sd, out var sdv)) { error = "--seed must be an integer."; return false; }
                    options.Seed = sdv;
                    break;
                case "--project-manifest":
                    if (!Next(args, ref i, out var pm)) { error = "--project-manifest requires a path."; return false; }
                    options.ProjectManifestPath = pm;
                    break;
                case "--resume-project-manifest":
                    if (!Next(args, ref i, out var rpm)) { error = "--resume-project-manifest requires a path."; return false; }
                    options.ResumeProjectManifestPath = rpm;
                    break;
                case "--review-report":
                    if (!Next(args, ref i, out var rrp)) { error = "--review-report requires a path."; return false; }
                    options.ReviewReportPath = rrp;
                    break;
                case "--operation":
                    if (!Next(args, ref i, out var op)) { error = "--operation requires validate, audit, repair, or repair-csrun."; return false; }
                    if (!IsValidOperation(op)) { error = "--operation must be validate, audit, repair, or repair-csrun."; return false; }
                    options.Operation = op.ToLowerInvariant();
                    options.OperationExplicitlySpecified = true;
                    break;
                case "--init-behavioral-ledger":
                    if (!Next(args, ref i, out var ibl)) { error = "--init-behavioral-ledger requires a path."; return false; }
                    options.InitBehavioralLedgerPath = ibl;
                    if (!options.OperationExplicitlySpecified) { options.Operation = "repair"; }
                    break;
                case "--behavioral-ledger":
                    if (!Next(args, ref i, out var bl)) { error = "--behavioral-ledger requires a path."; return false; }
                    options.BehavioralLedgerPath = bl;
                    if (!options.OperationExplicitlySpecified) { options.Operation = "repair"; }
                    break;
                case "--next-packet":
                    options.NextPacket = true;
                    break;
                case "--record-reviews":
                    if (!Next(args, ref i, out var rrv)) { error = "--record-reviews requires a review JSON path."; return false; }
                    options.RecordReviewsPath = rrv;
                    break;
                case "--consumer-apis":
                    if (!Next(args, ref i, out var cav)) { error = "--consumer-apis requires an example id (uid#ordinal)."; return false; }
                    options.ConsumerApisExampleId = cav;
                    break;
                case "--packet-size":
                    if (!Next(args, ref i, out var ps)) { error = "--packet-size requires a count."; return false; }
                    if (!int.TryParse(ps, out var psv) || psv is < 1 or > DocfxWorkPackets.MaxPacketSize) { error = $"--packet-size must be between 1 and {DocfxWorkPackets.MaxPacketSize}."; return false; }
                    options.PacketSize = psv;
                    break;
                case "--retry-blocked":
                    options.RetryBlocked = true;
                    break;
                case "--write-overwrite":
                    if (!Next(args, ref i, out var wo)) { error = "--write-overwrite requires a request JSON path."; return false; }
                    options.WriteOverwriteRequestPath = wo;
                    break;
                case "--json":
                    options.Json = true;
                    break;
                default:
                    if (TrySplit(arg, "--repo-root", out var v1)) { options.RepoRoot = v1; break; }
                    if (TrySplit(arg, "--docfx", out var v2)) { options.DocfxPath = v2; break; }
                    if (TrySplit(arg, "--configuration", out var v3)) { options.Configuration = v3; break; }
                    if (TrySplit(arg, "--framework", out var v4)) { options.Framework = v4; options.FrameworkExplicitlySpecified = true; break; }
                    if (TrySplit(arg, "--assessment-queue", out var v5a)) { options.AssessmentQueuePath = v5a; break; }
                    if (TrySplit(arg, "--sample-reference-mode", out var v7))
                    {
                        if (!IsValidSampleReferenceMode(v7)) { error = "--sample-reference-mode must be 'project' or 'package'."; return false; }
                        options.SampleReferenceMode = v7.ToLowerInvariant();
                        break;
                    }
                    if (TrySplit(arg, "--sample-parallelism", out var v6) &&
                        int.TryParse(v6, out var spvInline) && spvInline >= 1)
                    {
                        options.SampleParallelism = spvInline;
                        break;
                    }
                    if (TrySplit(arg, "--build-parallelism", out var v8) &&
                        int.TryParse(v8, out var bpvInline) && bpvInline >= 1)
                    {
                        options.BuildParallelism = bpvInline;
                        break;
                    }
                    if (TrySplit(arg, "--process-timeout-minutes", out var v9) &&
                        int.TryParse(v9, out var ptvInline) && ptvInline is >= 1 and <= 180)
                    {
                        options.ProcessTimeoutMinutes = ptvInline;
                        break;
                    }
                    if (TrySplit(arg, "--execution-profile", out var v10) && IsValidExecutionProfile(v10))
                    {
                        options.ExecutionProfile = v10.ToLowerInvariant();
                        break;
                    }
                    if (TrySplit(arg, "--progress-file", out var v10p) && !string.IsNullOrWhiteSpace(v10p))
                    {
                        options.ProgressFilePath = v10p;
                        break;
                    }
                    if (TrySplit(arg, "--project", out var v11) && !string.IsNullOrWhiteSpace(v11))
                    {
                        options.ProjectHints.Add(v11);
                        break;
                    }
                    if (TrySplit(arg, "--uid", out var v11u) && !string.IsNullOrWhiteSpace(v11u))
                    {
                        options.UidSelectors.Add(v11u);
                        break;
                    }
                    if (TrySplit(arg, "--seed", out var v12) && long.TryParse(v12, out var seedInline))
                    {
                        options.Seed = seedInline;
                        break;
                    }
                    if (TrySplit(arg, "--project-manifest", out var v13) && !string.IsNullOrWhiteSpace(v13))
                    {
                        options.ProjectManifestPath = v13;
                        break;
                    }
                    if (TrySplit(arg, "--resume-project-manifest", out var v18) && !string.IsNullOrWhiteSpace(v18))
                    {
                        options.ResumeProjectManifestPath = v18;
                        break;
                    }
                    if (TrySplit(arg, "--review-report", out var v19) && !string.IsNullOrWhiteSpace(v19))
                    {
                        options.ReviewReportPath = v19;
                        break;
                    }
                    if (TrySplit(arg, "--operation", out var v20))
                    {
                        if (!IsValidOperation(v20)) { error = "--operation must be validate, audit, repair, or repair-csrun."; return false; }
                        options.Operation = v20.ToLowerInvariant();
                        options.OperationExplicitlySpecified = true;
                        break;
                    }
                    if (TrySplit(arg, "--init-behavioral-ledger", out var v21) && !string.IsNullOrWhiteSpace(v21))
                    {
                        options.InitBehavioralLedgerPath = v21;
                        if (!options.OperationExplicitlySpecified) { options.Operation = "repair"; }
                        break;
                    }
                    if (TrySplit(arg, "--behavioral-ledger", out var v22) && !string.IsNullOrWhiteSpace(v22))
                    {
                        options.BehavioralLedgerPath = v22;
                        if (!options.OperationExplicitlySpecified) { options.Operation = "repair"; }
                        break;
                    }
                    if (TrySplit(arg, "--record-reviews", out var v23) && !string.IsNullOrWhiteSpace(v23))
                    {
                        options.RecordReviewsPath = v23;
                        break;
                    }
                    if (TrySplit(arg, "--consumer-apis", out var v25) && !string.IsNullOrWhiteSpace(v25))
                    {
                        options.ConsumerApisExampleId = v25;
                        break;
                    }
                    if (TrySplit(arg, "--packet-size", out var v24) &&
                        int.TryParse(v24, out var psvInline) && psvInline is >= 1 and <= DocfxWorkPackets.MaxPacketSize)
                    {
                        options.PacketSize = psvInline;
                        break;
                    }
                    if (TrySplit(arg, "--write-overwrite", out var v14) && !string.IsNullOrWhiteSpace(v14))
                    {
                        options.WriteOverwriteRequestPath = v14;
                        break;
                    }
                    error = $"Unknown argument: {arg}\nFor the options, run: docfx --help";
                    return false;
            }
        }

        return TryValidateWorkQueue(options, out error);
    }

    private static bool TryValidateWorkQueue(Options options, out string error)
    {
        error = string.Empty;
        if (!options.WorkQueueRequested)
        {
            if (options.PacketSize is not null || options.RetryBlocked)
            {
                error = "--packet-size and --retry-blocked require --next-packet or --record-reviews.";
            }

            return error.Length == 0;
        }

        // The packet is the only thing this command prints on stdout.
        options.Json = true;
        if (!options.OperationExplicitlySpecified)
        {
            options.Operation = "repair";
        }

        if (options.Operation == "validate")
        {
            error = "--next-packet and --record-reviews require --operation audit, repair, or repair-csrun.";
        }
        else if (options.BuildApiModel || options.ValidateSamples || options.VerifyDocfxBuild)
        {
            error = "--next-packet and --record-reviews cannot be combined with --build-api-model, --validate-samples, or --verify-docfx-build. Run the final gate as a separate command.";
        }
        else if (options.DryRun || options.ResumeProjectManifestPath is not null)
        {
            error = "--next-packet and --record-reviews cannot be combined with --dry-run or --resume-project-manifest.";
        }
        else if (options.ConsumerApisExampleId is not null && (options.NextPacket || options.RecordReviewsPath is not null))
        {
            error = "--consumer-apis only reads. Run it without --next-packet and --record-reviews.";
        }
        else if (options.InitBehavioralLedgerPath is not null)
        {
            error = "--next-packet and --record-reviews create or resume the ledger themselves. Pass --behavioral-ledger instead of --init-behavioral-ledger.";
        }
        else if (options.RunActionInventory || options.WriteOverwriteRequestPath is not null)
        {
            // Both are complete commands of their own that run before the work queue, which would then never run.
            error = "--next-packet, --record-reviews and --consumer-apis cannot be combined with --run-action-inventory or --write-overwrite. Run them as separate commands.";
        }

        return error.Length == 0;
    }

    public static void PrintUsage(string scriptId)
    {
        DocfxOutput.Out.WriteLine(
            $"""
            {scriptId} - validate DocFX documentation for .NET public APIs.

            By default this performs FAST, no-build validation of Markdown, prose, and DocFX
            API-overwrite layout. The default path never runs dotnet, msbuild, docfx, or gh; it
            reads existing DocFX YAML metadata when present and otherwise scans source for a
            conservative API model. Compilation and network access are strictly opt-in.

            Usage:
              dnx Codebelt.Agentic.Cli --yes -- docfx [options]

            Modes (opt-in, each enables exactly one class of external process):
              (default)                Fast Markdown/overwrite/API-overwrite validation. No build.
              --validate-samples       Compile generated C# documentation samples (dotnet). The only
                                      default-supported path that compiles samples. Each sample has an
                                      isolated project; one batched solution build compiles them all.
              --build-api-model        Reflection-backed API discovery from compiled assemblies. Builds
                                      only the documented project graph (dotnet). Alias: --strict-api-discovery.
              --verify-docfx-build     Run DocFX against a temp copy of the repository (docfx).
              --run-action-inventory   Export source-bound example inventory only; no builds or execution.
              --generate-run-actions   Generate, validate, apply and verify Native/Docker run actions (see
                                      references/run-actions.md); every following flag belongs to that mode.
              --search-examples        Run GitHub code search per documented package (gh). Use with --assessment-queue.

            Options:
              --repo-root <path>       Repository root. Default: current directory.
              --docfx <path>           Path to docfx.json. Default: .docfx/docfx.json under repo root.
              --configuration <name>   Build configuration (only used by build/sample paths). Default: Release.
              --framework <tfm>        Optional runnable consumer TFM to validate against. Choose the
                                      TFM that selects the asset containing a conditional API; use net48
                                      for NETSTANDARD2_0 assets when modern assets omit the API
                                      (Native-only; Docker is Unsupported for .NET Framework targets).
                                      Never use netstandard* as an executable target.
              --validate-samples       Compile C# samples (opt-in). Default: disabled.
              --no-validate-samples    Explicitly disable sample compilation (already the default).
              --sample-reference-mode <project|package>
                                      Sample reference resolution. project (default) references the owning
                                      documented project(s); package references NuGet package ids where available.
              --sample-parallelism <n> Maximum MSBuild nodes for the batched sample build (1-16).
                                      Default: adaptive (2 conservative; up to half the available processors,
                                      capped at 16, on high-capacity machines).
                                      Override with env var DOCFX_DIGEST_SAMPLE_PARALLELISM.
              --build-parallelism <n> Maximum MSBuild nodes for the documented project build (1-16).
                                      Override with env var DOCFX_DIGEST_BUILD_PARALLELISM.
              --execution-profile <auto|conservative|high-capacity>
                                      auto (default) selects high-capacity above 8 available logical processors
                                      and 32 GiB available memory; high-capacity overlaps DocFX verification with
                                      API/sample work and favors resource use over wall-clock time.
                                      Override with env var DOCFX_DIGEST_EXECUTION_PROFILE.
              --process-timeout-minutes <n>
                                      Child-process timeout from 1-180 minutes. Default: 30.
                                      Override with env var DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES.
              --quiet, --no-heartbeat
                                      Suppress start/heartbeat progress chatter on stderr for long-running
                                      child processes while keeping final [✓]/[x] phase markers.
              --progress-file <path>  Write atomic JSON progress snapshots for work-packet commands
                                      (operation id, pid, stale time, and terminal outcome). Default:
                                      temp storage under dotnet-docfx-digest/progress/. Must not be the
                                      ledger or review file; only an earlier snapshot is replaced.
              --build-api-model        Reflection-backed API discovery (opt-in). Default: no-build discovery.
              --changed-only           Validate only files changed according to git (git is read-only and allowed).
              --verify-docfx-build     Run DocFX against a temp copy of the repository (opt-in).
              --assessment-queue <path>
                                      Write a deterministic Markdown assessment work queue from validation diagnostics.
              --run-action-inventory   Export source-bound example inventory only; no builds or execution.
              --search-examples        Run GitHub code search for each documented package and embed real usage snippets in the
                                      assessment work queue. Requires the gh CLI to be authenticated. Use together with --assessment-queue.
              --clean-generated-metadata
                                      Remove DocFX-generated *.yml and manifest files under metadata.dest (opt-in).
                                      Runs only after the API model is built, so it never deletes YAML the fast path used.
              --no-clean-generated-metadata
                                      Leave DocFX-generated metadata files untouched (already the default).

            Project-scoped and UID-scoped authoring:
              --uid <uid-or-uid#ordinal>
                                      Repeatable. Restrict assessment queues, behavioral ledger obligations,
                                      sample compilation, run-action inventory, and completion reporting to
                                      the exact selected DocFX UID(s) or individual example identity
                                      (<uid>#<ordinal>). Rejects unknown or ambiguous selectors rather than
                                      expanding repository-wide. Explicitly selected unchanged examples stay
                                      in scope. Scoped runs never claim repository-wide completion.
              --project <hint>         Repeatable. Document only the matching project packet(s). A hint
                                      resolves against project path, file name, assembly name, or package id
                                      and must match exactly one project. Scoped runs never claim repo completion.
              --dry-run                Representative run: select one clean project from each metadata
                                      destination group (or all explicit --project packets). Persist the initial
                                      baseline with --project-manifest, author the selected packets, then resume it.
              --seed <integer>         Seed the dry-run selection so it is reproducible. A seed is generated and
                                      reported when omitted.
              --project-manifest <path>
                                      Write a deterministic BOM-less project packet manifest (groups, packets,
                                      ownership, initial dirty paths, and family exemptions) and continue.
              --resume-project-manifest <path>
                                      Resume the exact selected packets and initial dirty-file baseline from a
                                      prior manifest. Use this after authoring so newly created dry-run files are
                                      validated without treating them as pre-existing user work.
              --review-report <path>  Required with --resume-project-manifest. Complete the generated sibling
                                      *.review.json file with page-specific evidence, purpose/outcome, observable
                                      result, and cross-page pattern comparison before scoped completion.
              --operation <validate|audit|repair|repair-csrun>
                                      Operation mode. Default: validate (ordinary deterministic validation).
                                      audit, repair, and repair-csrun enforce behavioral review accounting.
              --init-behavioral-ledger <path>
                                      Materialize or refresh the behavioral review ledger JSON in temp/session
                                      storage from the authoritative in-scope example inventory.
              --behavioral-ledger <path>
                                      Reconcile the behavioral evidence ledger against the authoritative in-scope
                                      example inventory before permitting completion.
                                      Both ledger arguments accept 'auto': a stable per-repository, per-operation,
                                      per-scope path in a git-ignored .bot directory when one exists, else in temp.
              --next-packet           Start or resume an audit/repair/repair-csrun work queue. Prints one compact
                                      JSON packet of examples to review, the progress so far, and the next command.
                                      Creates the ledger when it is missing (default path: auto). Exit code 0 means
                                      the command worked; it never means the work is complete.
              --record-reviews <path>  Save the reviews in a JSON file to the ledger, then print the next packet.
                                      Exit code 1 means at least one review was rejected and not saved.
              --consumer-apis <id>    Print every consumer API that was found for one example. Changes nothing.
              --packet-size <n>       Force the number of examples in the packet (1-15). Default: adaptive.
              --retry-blocked         Put blocked examples back into the packet after their prerequisite is available.
              --write-overwrite <path> Safe structured overwrite writer. Reads a JSON request with
                                      file/uid/mapping/prose/fence fields, validates it, preserves BOM/line
                                      endings, refuses to replace dirty or duplicate-UID files, and exits.
              --json                   Emit a machine-readable JSON summary (includes processes + phase timings).
              --help                   Print this usage.

            Exit codes:
              0  Validation passed.
              1  Validation failed.
              2  Invalid arguments.
              3  Repository root does not exist.
              4  DocFX configuration file not found.
              5  Build failed (only reachable with --build-api-model).
              6  Public API discovery failed (only reachable with --build-api-model).
              7  Sample compilation failed (only reachable with --validate-samples).
              8  Unexpected internal error.
            """);
    }

    private static bool IsValidSampleReferenceMode(string value) =>
        string.Equals(value, "project", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "package", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidExecutionProfile(string value) =>
        string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "conservative", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "high-capacity", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidOperation(string value) =>
        string.Equals(value, "validate", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "audit", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "repair", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "repair-csrun", StringComparison.OrdinalIgnoreCase);

    private static bool Next(string[] args, ref int i, out string value)
    {
        if (i + 1 >= args.Length)
        {
            value = string.Empty;
            return false;
        }

        value = args[++i];
        return true;
    }

    private static bool TrySplit(string arg, string name, out string value)
    {
        var prefix = name + "=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }
}
