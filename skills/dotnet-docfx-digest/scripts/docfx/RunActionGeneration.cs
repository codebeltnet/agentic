using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PsValue;

internal sealed partial class DocfxRunActionGenerator
{
    private static readonly Regex AssociationBlock = new(@"(?s)(?:\A|(?:\r\n|\n|\r){1,2})<!-- docfx-run-actions:start -->.*?<!-- docfx-run-actions:end -->");

    private sealed class PendingVerification
    {
        public required int ResultIndex { get; init; }
        public required string Id { get; init; }
        public required string ExampleId { get; init; }
        public required string Transport { get; init; }
        public required string Strategy { get; init; }
        public required string ExecutionScript { get; init; }
        public required string EvidencePath { get; init; }
        public string? EngineSha256 { get; init; }
        public string? EngineTag { get; init; }

        public string TransportLabel => Transport == "native" ? "Native" : "Docker";
    }

    private sealed record VerificationResult(int ResultIndex, string Transport, string State, string EvidencePath, string? Error);

    private sealed class VerificationEngine
    {
        public required string? Path { get; init; }
        public required string? Tag { get; init; }
        public required string? Sha256 { get; init; }
    }

    private RunActionSampleTools? _sampleTools;

    private RunActionSampleTools SampleTools => _sampleTools ??= new RunActionSampleTools(SampleToolsSourcePath(), _host.SampleToolsAssembly, _host.Environment);

    private bool VerifiesTransport(string transport) =>
        _o.Verify == RunActionVerify.Both || string.Equals(_o.Verify.ToString(), transport, StringComparison.OrdinalIgnoreCase);

    private VerificationEngine ResolveCsrunEngine()
    {
        var engine = SampleTools.ResolveEngine();
        return new VerificationEngine
        {
            Path = T(P(engine, "Path")) ? S(P(engine, "Path")) : null,
            Tag = T(P(engine, "Tag")) ? S(P(engine, "Tag")) : null,
            Sha256 = T(P(engine, "Sha256")) ? S(P(engine, "Sha256")) : null
        };
    }

    private static string GetEngineFailureReason(string message)
    {
        bool Has(string pattern) => Regex.IsMatch(message, pattern, RegexOptions.IgnoreCase);
        if (Has("HTTP 403") && Has("no verified cached engine")) return "github-403-no-cached-engine";
        if (Has("HTTP 429") && Has("no verified cached engine")) return "github-429-no-cached-engine";
        if (Has("csrun engine asset not found")) return "engine-path-not-found";
        return "engine-resolution-failed";
    }

    /// <summary>Changes to any generator source invalidate cached verification evidence.</summary>
    private string ComputeToolHash()
    {
        var files = new List<string> { Path.Combine(_scriptsDirectory, "docfx.cs") };
        var sourceDirectory = Path.Combine(_scriptsDirectory, "docfx");
        if (Directory.Exists(sourceDirectory))
        {
            files.AddRange(Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories)
                .OrderBy(file => Rel(_scriptsDirectory, file), StringComparer.OrdinalIgnoreCase));
        }

        var bundle = string.Join("\n", files.Where(System.IO.File.Exists).Select(file => Rel(_scriptsDirectory, file) + "\n" + System.IO.File.ReadAllText(file)));
        return Hash(bundle + System.IO.File.ReadAllText(SampleToolsSourcePath()));
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 7: Generation & Verification
    // ---------------------------------------------------------------------------------------------
    private int RunGenerate()
    {
        if (_duplicateRecipeKeys.Count > 0)
        {
            throw new InvalidOperationException($"Duplicate recipe for {_duplicateRecipeKeys[0]}");
        }

        var examplesToProcess = _uidScope?.SelectedExamples ?? _normalizedExamples;
        HashSet<string>? verifyTargetIds = null;
        if (_o.Ids.Count > 0)
        {
            var matched = SelectTargetExamples([.. _o.Ids]);
            if (_uidScope is not null) matched = matched.Where(ex => _uidScope.SelectedExampleIdSet.Contains(ex.ExampleId)).ToList();
            if (matched.Count == 0)
            {
                var message = $"No examples matched --id selector(s): {string.Join(", ", _o.Ids)}";
                if (_o.SummaryJson || _o.Json) WriteJson(new JsonObject { ["schemaVersion"] = 2, ["exitCode"] = 3, ["failureReason"] = "example-not-found", ["error"] = message });
                else Err.WriteLine(message);
                return 3;
            }

            verifyTargetIds = new HashSet<string>(matched.Select(ex => ex.ExampleId), StringComparer.Ordinal);
        }

        var toolHash = ComputeToolHash();
        var resultMaps = new List<JsonObject>();
        var pending = new List<PendingVerification>();
        var manifestEntries = new List<JsonObject>();
        var associations = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
        var pages = _uidScope is not null
            ? _uidScope.SelectedPages
            : Arr(P(_inventory, "examples")).Select(ex => P(ex, "file")).Concat(Arr(P(_inventory, "associatedPages")))
                .Where(T).Select(S).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var page in pages) AssertRepositoryPath(page);

        // Preflight the verification engine BEFORE mutating any file or manifest!
        VerificationEngine? engine = null;
        if (!string.IsNullOrEmpty(_o.EnginePath))
        {
            var fullEnginePath = Path.GetFullPath(_o.EnginePath);
            if (!System.IO.File.Exists(fullEnginePath))
            {
                if (_o.Verify != RunActionVerify.None)
                {
                    WriteJson(new JsonObject
                    {
                        ["schemaVersion"] = 2,
                        ["exitCode"] = 1,
                        ["failureReason"] = "engine-path-not-found",
                        ["manifestPreserved"] = System.IO.File.Exists(_manifestPath),
                        ["error"] = $"csrun engine asset not found: {fullEnginePath}"
                    });
                    return 1;
                }

                throw new InvalidOperationException($"csrun engine asset not found: {fullEnginePath}");
            }

            engine = new VerificationEngine
            {
                Path = fullEnginePath,
                Tag = null,
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(fullEnginePath)))
            };
        }

        if (_o.Verify != RunActionVerify.None && engine is null && NeedsStandaloneEnginePreflight(examplesToProcess, verifyTargetIds))
        {
            try
            {
                engine = ResolveCsrunEngine();
            }
            catch (Exception ex)
            {
                WriteJson(new JsonObject
                {
                    ["schemaVersion"] = 2,
                    ["mode"] = "verify",
                    ["exitCode"] = 1,
                    ["failureReason"] = GetEngineFailureReason(ex.Message),
                    ["manifestPreserved"] = System.IO.File.Exists(_manifestPath),
                    ["error"] = ex.Message,
                    ["generated"] = 0,
                    ["unchanged"] = 0,
                    ["verified"] = 0,
                    ["failed"] = 1,
                    ["unresolved"] = 0,
                    ["intrinsic"] = 0,
                    ["skipped-by-category"] = new JsonObject()
                });
                return 1;
            }
        }

        var verificationReused = 0;
        foreach (var example in examplesToProcess)
        {
            var result = new JsonObject
            {
                ["id"] = example.Id,
                ["exampleId"] = example.ExampleId,
                ["fenceOrdinal"] = example.FenceOrdinal,
                ["file"] = Copy(P(example.Raw, "file")),
                ["uid"] = Copy(P(example.Raw, "uid")),
                ["sourceSha256"] = example.SourceSha256,
                ["status"] = "unresolved",
                ["coverage"] = "Unresolved",
                ["category"] = Copy(P(example.Classification, "category")),
                ["reasonCode"] = Copy(P(example.Classification, "reasonCode")),
                ["reason"] = null,
                ["native"] = "Unverified",
                ["nativeVerificationSource"] = "unverified",
                ["docker"] = "Unverified",
                ["dockerVerificationSource"] = "unverified"
            };
            try
            {
                ProcessExample(example, result, toolHash, verifyTargetIds, ref engine, pending, resultMaps.Count, manifestEntries, associations, ref verificationReused);
            }
            catch (Exception ex)
            {
                result["status"] = "failed";
                result["reason"] = ex.Message;
            }
            finally
            {
                resultMaps.Add(result);
            }
        }

        var (verificationExecuted, verificationFailed) = RunVerifications(pending, resultMaps);

        bool IsFailed(JsonObject r) => Eq(r["status"], "failed") || Eq(r["native"], "Failed") || Eq(r["docker"], "Failed");
        var hasHardFailure = resultMaps.Any(IsFailed);
        var skipMutations = _o.Verify != RunActionVerify.None && hasHardFailure;
        // Never replace or destroy a previous manifest or page associations as a side effect of any hard verification failure.
        var manifestPreserved = skipMutations && System.IO.File.Exists(_manifestPath);

        if (!skipMutations)
        {
            UpdatePages(pages, associations);
            UpdateDocfxConfiguration();
            WriteManifest(examplesToProcess, manifestEntries);
            WriteChanged(Path.Combine(_workspace, DocfxRunActionDeliverables.MaterializerFileName),
                System.IO.File.ReadAllText(Path.Combine(_scriptsDirectory, "..", "assets", DocfxRunActionDeliverables.MaterializerFileName)));
            var buildImagePath = Path.Combine(_workspace, "BuildDocfxImage.ps1");
            if (System.IO.File.Exists(buildImagePath))
            {
                AssertRepositoryPath(buildImagePath);
                var original = System.IO.File.ReadAllText(buildImagePath);
                WritePage(buildImagePath, original, DocfxBuildDocfxImageScript.Update(original));
            }
        }

        var failedTotal = resultMaps.Count(IsFailed);
        var unresolvedTotal = resultMaps.Count(r => Eq(r["coverage"], "Unresolved"));
        var exitCode = failedTotal > 0 ? 1 : unresolvedTotal > 0 ? 2 : 0;
        if (_o.SummaryJson)
        {
            WriteJson(BuildSummary(resultMaps, verifyTargetIds, exitCode, manifestPreserved, failedTotal, unresolvedTotal, verificationExecuted, verificationReused, verificationFailed));
        }
        else
        {
            // ConvertTo-Json unwraps a single piped result into an object.
            Out.WriteLine(resultMaps.Count switch
            {
                0 => "[]",
                1 => Json(resultMaps[0]),
                _ => Json(NodeArray(resultMaps))
            });
        }

        return exitCode;
    }

    private bool NeedsStandaloneEnginePreflight(List<NormalizedRunActionExample> examples, HashSet<string>? verifyTargetIds)
    {
        foreach (var ex in examples)
        {
            if (verifyTargetIds is not null && !verifyTargetIds.Contains(ex.ExampleId)) continue;
            var recipe = FindMatchingRecipe(ex);
            if (recipe is not null && (T(P(recipe, "intrinsicLimitation")) || Has(recipe, "repository") || Eq(P(recipe, "mode"), "host") || Has(recipe, "hostHarness"))) continue;
            if (recipe is null && ex.SourceSha256 == KnownIntegrationSourceSha256) continue;
            var manifest = P(recipe, "manifest");
            var framework = T(manifest) && Has(manifest, "framework") && T(P(manifest, "framework")) ? S(P(manifest, "framework")) : _o.Framework;
            if (IsNetFrameworkTfm(framework) && (_o.Verify == RunActionVerify.Docker || !_isWindowsHost)) continue;
            if (T(manifest)) return true;
            if (recipe is null && !T(P(ex.Raw, "source")) && ex.Eligible && ex.Standalone != ex.IsTest && !ShebangDirective.IsMatch(ex.Source)) return true;
        }

        return false;
    }

    private static JsonObject KnownIntegrationRecipe() => new()
    {
        ["repository"] = DocfxRunActionScriptPairs.ManagedApplicationRepository,
        ["commit"] = DocfxRunActionScriptPairs.ManagedApplicationCommit,
        ["project"] = DocfxRunActionScriptPairs.ManagedApplicationProject,
        ["test"] = DocfxRunActionScriptPairs.ManagedApplicationTest,
        ["framework"] = DocfxRunActionScriptPairs.ManagedApplicationFramework,
        ["image"] = DocfxRunActionScriptPairs.ManagedApplicationImage
    };

    private void ProcessExample(
        NormalizedRunActionExample exObj,
        JsonObject result,
        string toolHash,
        HashSet<string>? verifyTargetIds,
        ref VerificationEngine? engine,
        List<PendingVerification> pending,
        int resultIndex,
        List<JsonObject> manifestEntries,
        Dictionary<string, Dictionary<int, string>> associations,
        ref int verificationReused)
    {
        var example = exObj.Raw;
        var displayedSource = exObj.DisplayedSource;
        var id = exObj.Id;
        if (T(P(example, "contextError")))
        {
            result["reason"] = Copy(P(example, "contextError"));
            return;
        }

        if (T(P(example, "sourceSha256")) && S(P(example, "sourceSha256")) != exObj.SourceSha256)
        {
            throw new InvalidOperationException("The inventory and generator disagree on the displayed source hash.");
        }

        var recipe = FindMatchingRecipe(exObj);
        if (recipe is not null && Has(recipe, "harness"))
        {
            throw new InvalidOperationException("Move the executable C# into the displayed sample and update its recipe hash.");
        }

        var strategy = "standalone";
        // Known, inspected integration source. No API-name heuristic may substitute a different test.
        if (recipe is null && exObj.SourceSha256 == KnownIntegrationSourceSha256)
        {
            recipe = KnownIntegrationRecipe();
        }

        var isTest = P(example, "isTest");
        if (T(P(recipe, "intrinsicLimitation")))
        {
            if (T(P(recipe, "manifest")) || T(P(recipe, "repository")) || T(P(recipe, "hostHarness")))
            {
                throw new InvalidOperationException("An intrinsic limitation cannot also supply an execution recipe.");
            }

            result["status"] = "unsupported";
            result["coverage"] = "Intrinsically non-executable";
            result["category"] = "intrinsic";
            result["reasonCode"] = "intrinsic-limitation";
            result["reason"] = Copy(P(recipe, "intrinsicLimitation"));
            result["native"] = "Unsupported";
            result["docker"] = "Unsupported";
            return;
        }

        var manifestRecipe = P(recipe, "manifest");
        if (recipe is not null && Has(recipe, "repository"))
        {
            strategy = "repository";
        }
        else if (recipe is not null && (Eq(P(recipe, "mode"), "host") || Has(recipe, "hostHarness") || (T(manifestRecipe) && Eq(P(manifestRecipe, "mode"), "host"))))
        {
            strategy = "host";
        }
        else if (T(P(example, "source")) && !(recipe is not null && Has(recipe, "manifest")))
        {
            result["reason"] = "Inspect the maintained project and source for exact published dependencies or a pinned repository test.";
            return;
        }
        else if (recipe is null && (!T(P(example, "eligible")) || Eq(P(example, "standalone"), isTest) || ShebangDirective.IsMatch(exObj.Source)))
        {
            result["reason"] = "Resolve the dependencies and entry point from the source project, published assets, and maintained tests.";
            return;
        }

        if (recipe is not null && !T(manifestRecipe) && strategy is not ("repository" or "host"))
        {
            throw new InvalidOperationException("A recipe must supply a standalone manifest, hostHarness, or pinned repository test.");
        }

        var recipeHarness = P(recipe, "hostHarness");
        var effectiveFramework = strategy switch
        {
            "repository" => Has(recipe, "framework") && T(P(recipe, "framework")) ? S(P(recipe, "framework")) : _o.Framework,
            "host" => Has(recipe, "hostHarness") && T(recipeHarness) && Has(recipeHarness, "framework") && T(P(recipeHarness, "framework")) ? S(P(recipeHarness, "framework"))
                : T(manifestRecipe) && Has(manifestRecipe, "framework") && T(P(manifestRecipe, "framework")) ? S(P(manifestRecipe, "framework"))
                : _o.Framework,
            _ => T(manifestRecipe) && Has(manifestRecipe, "framework") && T(P(manifestRecipe, "framework")) ? S(P(manifestRecipe, "framework")) : _o.Framework
        };
        var isNetFrameworkTarget = IsNetFrameworkTfm(effectiveFramework);
        var transports = new List<string> { "native", "docker" };
        foreach (var transport in new[] { "native", "docker" })
        {
            var unsupported = P(P(recipe, "unsupportedTransports"), transport);
            if (T(unsupported))
            {
                result[transport] = "Unsupported";
                result[$"{transport}VerificationSource"] = "unsupported";
                result[$"{transport}Reason"] = Copy(unsupported);
                transports.Remove(transport);
            }
        }

        if (isNetFrameworkTarget && transports.Contains("docker"))
        {
            result["docker"] = "Unsupported";
            result["dockerVerificationSource"] = "unsupported";
            result["dockerReason"] = NetFrameworkDockerUnsupportedReason;
            transports.Remove("docker");
        }

        if (transports.Count == 0)
        {
            result["status"] = "unsupported";
            result["coverage"] = "Intrinsically non-executable";
            result["reason"] = $"Native: {S(result["nativeReason"])} Docker: {S(result["dockerReason"])}";
            return;
        }

        result["strategy"] = strategy;
        if (strategy is "standalone" or "host") result["executionSourceSha256"] = Hash(displayedSource);
        JsonNode? image = T(P(recipe, "csrunImage")) ? Copy(P(recipe, "csrunImage")) : JsonValue.Create(_o.CsrunImage);
        var imageText = S(image);
        var fingerprint = Hash($"{toolHash}|{exObj.SourceSha256}|{strategy}|{_o.Framework}|{imageText}|{S(result["executionSourceSha256"])}|" + JsonCompress(recipe));

        JsonObject? manifestObject = null;
        JsonObject? hostHarness = null;
        if (strategy == "standalone")
        {
            if (recipe is not null)
            {
                manifestObject = new JsonObject();
                if (manifestRecipe is JsonObject manifestSource)
                {
                    foreach (var (key, value) in manifestSource) manifestObject[key] = Copy(value);
                }
            }
            else
            {
                manifestObject = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["mode"] = T(isTest) ? "test" : "console",
                    ["framework"] = _o.Framework,
                    ["dependsOn"] = T(isTest) ? StrArray([DefaultXunitPin]) : new JsonArray()
                };
                var sdk = S(exObj.Dependencies["sdk"]);
                if (sdk.Length > 0 && !string.Equals(sdk, "Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase))
                {
                    AddMemberForce(manifestObject, "sdk", sdk);
                }

                var autoReferences = NonBlankUnique(exObj.Dependencies["frameworkReferences"]);
                if (autoReferences.Count > 0) AddMemberForce(manifestObject, "frameworkReferences", StrArray(autoReferences));
            }

            if (Has(manifestObject, "source") && Normalize(S(P(manifestObject, "source"))) != displayedSource)
            {
                throw new InvalidOperationException("Manifest source differs from displayed C#.");
            }

            AddMemberForce(manifestObject, "source", displayedSource);
        }
        else if (strategy == "host")
        {
            var harness = Has(recipe, "hostHarness") && T(recipeHarness) ? recipeHarness : new JsonObject();
            var hostFramework = Has(harness, "framework") && T(P(harness, "framework")) ? S(P(harness, "framework"))
                : T(manifestRecipe) && T(P(manifestRecipe, "framework")) ? S(P(manifestRecipe, "framework"))
                : _o.Framework;
            var hostDeps = Has(harness, "dependsOn") && T(P(harness, "dependsOn")) ? Arr(P(harness, "dependsOn")).Select(S).ToList()
                : T(manifestRecipe) && T(P(manifestRecipe, "dependsOn")) ? Arr(P(manifestRecipe, "dependsOn")).Select(S).ToList()
                : [];
            hostHarness = new JsonObject
            {
                ["sdk"] = Has(harness, "sdk") && T(P(harness, "sdk")) ? S(P(harness, "sdk")) : "Microsoft.NET.Sdk.Web",
                ["framework"] = hostFramework,
                ["dependsOn"] = StrArray(hostDeps),
                ["probePath"] = Has(harness, "probePath") ? S(P(harness, "probePath")) : "/",
                ["probeMethod"] = Has(harness, "probeMethod") && T(P(harness, "probeMethod")) ? S(P(harness, "probeMethod")) : "GET",
                ["timeoutSeconds"] = Has(harness, "timeoutSeconds") && T(P(harness, "timeoutSeconds")) ? I(P(harness, "timeoutSeconds")) : 15,
                ["expectedStatusCode"] = Has(harness, "expectedStatusCode") && T(P(harness, "expectedStatusCode")) ? I(P(harness, "expectedStatusCode")) : 0,
                ["expectedBodyContains"] = Has(harness, "expectedBodyContains") && T(P(harness, "expectedBodyContains")) ? S(P(harness, "expectedBodyContains")) : string.Empty,
                ["startupDelayMs"] = Has(harness, "startupDelayMs") && T(P(harness, "startupDelayMs")) ? I(P(harness, "startupDelayMs")) : 1000
            };
        }

        string manifestJson = string.Empty;
        Func<string, string> pairScript;
        if (strategy == "repository")
        {
            var pair = DocfxRunActionScriptPairs.RepositoryPair(S(P(recipe, "repository")), S(P(recipe, "commit")), S(P(recipe, "project")),
                S(P(recipe, "test")), S(P(recipe, "framework")), S(P(recipe, "image")));
            pairScript = transport => transport == "native" ? pair.Native : pair.Docker;
        }
        else if (strategy == "host")
        {
            var pair = DocfxRunActionScriptPairs.HostPair(displayedSource, S(hostHarness!["framework"]), S(hostHarness["sdk"]),
                Arr(hostHarness["dependsOn"]).Select(S).ToList(), S(hostHarness["probePath"]), S(hostHarness["probeMethod"]),
                I(hostHarness["timeoutSeconds"]), I(hostHarness["expectedStatusCode"]), S(hostHarness["expectedBodyContains"]),
                I(hostHarness["startupDelayMs"]), imageText);
            pairScript = transport => transport == "native" ? pair.Native : pair.Docker;
        }
        else
        {
            manifestJson = Json(manifestObject);
            var pair = SampleTools.Pair(manifestJson, imageText);
            pairScript = transport => S(P(pair, transport));
        }

        JsonObject manifestEntry = strategy switch
        {
            "repository" => new JsonObject
            {
                ["id"] = id,
                ["exampleId"] = exObj.ExampleId,
                ["uid"] = Copy(P(example, "uid")),
                ["fenceOrdinal"] = exObj.FenceOrdinal,
                ["strategy"] = "repository",
                ["transports"] = StrArray(transports),
                ["repository"] = Copy(P(recipe, "repository")),
                ["commit"] = Copy(P(recipe, "commit")),
                ["project"] = Copy(P(recipe, "project")),
                ["test"] = Copy(P(recipe, "test")),
                ["framework"] = Copy(P(recipe, "framework")),
                ["image"] = Copy(P(recipe, "image"))
            },
            "host" => new JsonObject
            {
                ["id"] = id,
                ["exampleId"] = exObj.ExampleId,
                ["uid"] = Copy(P(example, "uid")),
                ["fenceOrdinal"] = exObj.FenceOrdinal,
                ["strategy"] = "host",
                ["transports"] = StrArray(transports),
                ["framework"] = Copy(hostHarness!["framework"]),
                ["image"] = Copy(image),
                ["source"] = displayedSource,
                ["hostHarness"] = hostHarness
            },
            _ => new JsonObject
            {
                ["id"] = id,
                ["exampleId"] = exObj.ExampleId,
                ["uid"] = Copy(P(example, "uid")),
                ["fenceOrdinal"] = exObj.FenceOrdinal,
                ["strategy"] = "standalone",
                ["transports"] = StrArray(transports),
                ["image"] = Copy(image),
                ["manifest"] = manifestObject
            }
        };
        var changed = !_oldManifestById.TryGetValue(id, out var previous) || previous != JsonCompress(manifestEntry);

        JsonNode? verifyPair = null;
        var inVerifyScope = verifyTargetIds is null || verifyTargetIds.Contains(exObj.ExampleId);
        foreach (var transport in transports)
        {
            var script = Normalize(pairScript(transport));
            if (!DocfxBuildDocfxImageScript.Parses(script, out var syntaxErrors))
            {
                throw new InvalidOperationException($"Generated {transport} script has syntax errors: {syntaxErrors}");
            }

            var scriptHash = Hash(script);
            result[$"{transport}Sha256"] = scriptHash;
            var evidencePath = _evidenceDirectory is null ? null : Path.Combine(_evidenceDirectory, $"{_configHash}-{id}-{transport}-{scriptHash}.json");

            // Read existing cached evidence first (supports both unverified runs and --verify-changed reuse).
            JsonNode? cachedState = null;
            string? cachedLog = null;
            string? cachedEngineSha = null;
            if (evidencePath is not null && RunActionEvidenceCache.IsPrivateItem(evidencePath, directory: false, _cacheOwner))
            {
                try
                {
                    var evidence = PsJson.Parse(System.IO.File.ReadAllText(evidencePath));
                    var state = P(evidence, "state");
                    if ((Eq(state, "Verified") || Eq(state, "Failed")) &&
                        Regex.IsMatch(S(P(evidence, "log")), $@"\Adocfx-run-{Regex.Escape(id)}-{transport}-[a-f0-9]{{32}}\.log\z"))
                    {
                        var log = Path.Combine(_evidenceDirectory!, S(P(evidence, "log")));
                        if (RunActionEvidenceCache.IsPrivateItem(log, directory: false, _cacheOwner))
                        {
                            cachedState = Copy(state);
                            cachedLog = log;
                            if (Has(evidence, "engineSha256") && T(P(evidence, "engineSha256")))
                            {
                                cachedEngineSha = S(P(evidence, "engineSha256")).ToUpperInvariant();
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Unreadable evidence is treated as absent.
                }
            }

            var shouldRunVerify = inVerifyScope && VerifiesTransport(transport);
            if (shouldRunVerify && transport == "native" && isNetFrameworkTarget && !_isWindowsHost)
            {
                result["native"] = "Unverified";
                result["nativeReason"] = $"Framework '{effectiveFramework}' targets .NET Framework and requires Windows for Native verification.";
                if (!_o.Quiet)
                {
                    Err.WriteLine($"[skip] {exObj.ExampleId} (Native) -> Unverified ({effectiveFramework} requires Windows)");
                }

                continue;
            }

            var engineMatchesEvidence = strategy != "standalone" ||
                (engine is { Sha256: { Length: > 0 } engineSha } && cachedEngineSha is not null && cachedEngineSha == engineSha.ToUpperInvariant());
            if (shouldRunVerify && _o.VerifyChanged && !changed && Eq(cachedState, "Verified") && engineMatchesEvidence)
            {
                verificationReused++;
                result[transport] = cachedState;
                result[$"{transport}VerificationSource"] = "reused";
                result[$"{transport}Evidence"] = cachedLog;
                continue;
            }

            if (shouldRunVerify)
            {
                if (evidencePath is null)
                {
                    throw new InvalidOperationException("A private, user-owned directory is required to record run-action verification.");
                }

                var executionScript = script;
                if (strategy == "standalone")
                {
                    engine ??= ResolveCsrunEngine();
                    verifyPair ??= SampleTools.Pair(manifestJson, imageText, engine.Path);
                    executionScript = Normalize(S(P(verifyPair, transport)));
                }

                pending.Add(new PendingVerification
                {
                    ResultIndex = resultIndex,
                    Id = id,
                    ExampleId = exObj.ExampleId,
                    Transport = transport,
                    Strategy = strategy,
                    ExecutionScript = executionScript,
                    EvidencePath = evidencePath,
                    EngineSha256 = strategy == "standalone" ? engine?.Sha256 : null,
                    EngineTag = strategy == "standalone" ? engine?.Tag : null
                });
            }
            else if (T(cachedState))
            {
                result[transport] = Copy(cachedState);
                result[$"{transport}VerificationSource"] = "cached";
                result[$"{transport}Evidence"] = cachedLog;
            }
        }

        result["status"] = changed ? "generated" : "unchanged";
        result["coverage"] = transports.Count == 2 ? "Paired" : "Partially supported";
        if (T(P(recipe, "explanation"))) result["explanation"] = Copy(P(recipe, "explanation"));
        result["fingerprint"] = fingerprint;
        manifestEntries.Add(manifestEntry);
        var links = transports.Select(transport =>
            $"<a href=\"~/run-actions/{id}/{transport}.ps1\" data-transport=\"{transport}\">View {(transport == "native" ? "Native" : "Docker")} Script</a>");
        var note = strategy switch
        {
            "repository" => "<p>Runs the pinned repository test <code>" + WebUtility.HtmlEncode(S(P(recipe, "test"))) + "</code>.</p>",
            "host" => "<p>Starts the host with a timeout, performs the demonstrated action, and shuts down cleanly.</p>",
            _ => string.Empty
        };
        if (T(P(recipe, "explanation"))) note += "<p>" + WebUtility.HtmlEncode(S(P(recipe, "explanation"))) + "</p>";
        var link = $"<div class=\"docfx-run-actions\" data-example-id=\"{id}\">" + string.Join(" · ", links) + note + "</div>";
        var file = S(P(example, "file"));
        if (!associations.TryGetValue(file, out var byLine)) associations[file] = byLine = [];
        byLine[I(P(example, "startLine"))] = $"<!-- docfx-run-actions:start -->\n{link}\n<!-- docfx-run-actions:end -->";
    }

    private (int Executed, int Failed) RunVerifications(List<PendingVerification> pending, List<JsonObject> resultMaps)
    {
        if (pending.Count == 0)
        {
            return (0, 0);
        }

        var runner = _host.ScriptRunner ?? RunPowerShellScript;
        var total = pending.Count;
        var stopwatch = Stopwatch.StartNew();
        var progressLock = new object();
        int completed = 0, inFlight = 0, verified = 0, failed = 0;
        var lastActivity = DateTimeOffset.UtcNow;
        int executed = 0, failedCount = 0;

        foreach (var (transport, limit) in new[] { ("native", _effectiveNativeParallel), ("docker", _effectiveDockerParallel) })
        {
            var batch = pending.Where(item => item.Transport == transport).ToList();
            if (batch.Count == 0) continue;
            var results = new VerificationResult[batch.Count];
            using var done = new CancellationTokenSource();
            var work = Task.Run(() => Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = limit }, index =>
            {
                var item = batch[index];
                lock (progressLock) inFlight++;
                var itemWatch = Stopwatch.StartNew();
                var runName = $"docfx-run-{item.Id}-{item.Transport}-{Guid.NewGuid():N}";
                var tempScript = Path.Combine(_evidenceDirectory!, runName + ".ps1");
                var log = Path.Combine(_evidenceDirectory!, runName + ".log");
                var state = "Failed";
                string? error = null;
                try
                {
                    System.IO.File.WriteAllText(tempScript, item.ExecutionScript, new UTF8Encoding(false));
                    System.IO.File.WriteAllText(log, string.Empty);
                    var exitCode = runner(new RunActionScriptExecution(tempScript, log, item.ExampleId, item.Transport), CancellationToken.None);
                    state = exitCode == 0 ? "Verified" : "Failed";
                    var pendingEvidence = Path.Combine(_evidenceDirectory!, runName + ".tmp");
                    try
                    {
                        var evidence = new JsonObject { ["state"] = state, ["log"] = runName + ".log" };
                        if (item.Strategy == "standalone" && !string.IsNullOrEmpty(item.EngineSha256))
                        {
                            evidence["engineSha256"] = item.EngineSha256;
                            if (!string.IsNullOrEmpty(item.EngineTag)) evidence["engineTag"] = item.EngineTag;
                        }

                        System.IO.File.WriteAllText(pendingEvidence, JsonCompress(evidence));
                        RunActionEvidenceCache.RestrictToOwner(pendingEvidence, log);
                        System.IO.File.Move(pendingEvidence, item.EvidencePath, overwrite: true);
                    }
                    finally
                    {
                        if (System.IO.File.Exists(pendingEvidence)) System.IO.File.Delete(pendingEvidence);
                    }
                }
                catch (Exception ex)
                {
                    state = "Failed";
                    error = ex.Message;
                }
                finally
                {
                    try
                    {
                        System.IO.File.Delete(tempScript);
                    }
                    catch (Exception)
                    {
                    }

                    lock (progressLock)
                    {
                        inFlight--;
                        completed++;
                        if (state == "Verified") verified++;
                        else failed++;
                        lastActivity = DateTimeOffset.UtcNow;
                        if (!_o.Quiet)
                        {
                            Err.WriteLine($"[{completed}/{total}] Verifying {item.ExampleId} ({item.TransportLabel}) -> {state} ({itemWatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s)");
                        }
                    }
                }

                results[index] = new VerificationResult(item.ResultIndex, item.Transport, state, log, error);
            }));

            while (!work.Wait(250))
            {
                if (_o.Quiet || _o.NoHeartbeat) continue;
                lock (progressLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    if ((now - lastActivity).TotalSeconds >= _o.HeartbeatSeconds)
                    {
                        Err.WriteLine($"[heartbeat] Verification progress: {completed}/{total} completed ({inFlight} running, {verified} verified, {failed} failed, {stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s elapsed)");
                        lastActivity = now;
                    }
                }
            }

            work.GetAwaiter().GetResult();
            foreach (var verification in results)
            {
                var target = resultMaps[verification.ResultIndex];
                target[verification.Transport] = verification.State;
                target[$"{verification.Transport}VerificationSource"] = "executed";
                target[$"{verification.Transport}Evidence"] = verification.EvidencePath;
                if (!string.IsNullOrEmpty(verification.Error) && !T(target["reason"])) target["reason"] = verification.Error;
                executed++;
                if (verification.State == "Failed") failedCount++;
            }
        }

        return (executed, failedCount);
    }

    /// <summary>Runs a verification script with <c>pwsh -File</c>, appending stdout and stderr to the log as they arrive.</summary>
    private int RunPowerShellScript(RunActionScriptExecution execution, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", execution.ScriptPath }) startInfo.ArgumentList.Add(argument);
        if (_host.Environment is not null)
        {
            foreach (var (key, value) in _host.Environment) startInfo.Environment[key] = value;
        }

        using var log = new StreamWriter(execution.LogPath, append: false, new UTF8Encoding(false));
        var gate = new object();
        void Append(string? line)
        {
            if (line is null) return;
            lock (gate) log.WriteLine(line);
        }

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var registration = cancellationToken.Register(() => DocfxProcessRunner.TryKillProcess(process));
        process.WaitForExit();
        return process.ExitCode;
    }

    private void UpdatePages(List<string> pages, Dictionary<string, Dictionary<int, string>> associations)
    {
        // Apply edits by offset in the original text so each existing line ending is preserved.
        foreach (var page in pages)
        {
            if (!System.IO.File.Exists(page)) continue;
            var original = System.IO.File.ReadAllText(page);
            var edits = new List<(int Offset, int Length, string Text)>();
            var lines = LineMatches(original);
            HashSet<int>? inScopeStartLines = null;
            if (_uidScope is not null)
            {
                var pageAll = _normalizedExamples.Where(ex => ex.File == page).ToList();
                var pageSelected = pageAll.Where(ex => _uidScope.SelectedExampleIdSet.Contains(ex.ExampleId)).ToList();
                if (pageSelected.Count < pageAll.Count)
                {
                    inScopeStartLines = [.. pageSelected.Select(ex => ex.StartLine)];
                }
            }

            int FenceEnd(int line)
            {
                var end = line;
                while (end < lines.Count && !FenceLine.IsMatch(lines[end].Groups["text"].Value)) end++;
                if (end >= lines.Count) throw new InvalidOperationException($"Unclosed fence in {page}");
                return end;
            }

            if (inScopeStartLines is not null)
            {
                // Preserve sibling fence associations when UID scope targets only specific fence ordinal(s) on this page.
                var existingBlocks = AssociationBlock.Matches(original).ToList();
                foreach (var startLine in inScopeStartLines)
                {
                    var fence = lines[FenceEnd(startLine)];
                    var fenceEndOffset = fence.Index + fence.Groups["text"].Length;
                    foreach (var block in existingBlocks)
                    {
                        if (block.Index >= fenceEndOffset)
                        {
                            if (Regex.IsMatch(original.Substring(fenceEndOffset, block.Index - fenceEndOffset), @"^\s*$"))
                            {
                                edits.Add((block.Index, block.Length, string.Empty));
                            }

                            break;
                        }
                    }
                }
            }
            else
            {
                foreach (Match block in AssociationBlock.Matches(original)) edits.Add((block.Index, block.Length, string.Empty));
            }

            if (associations.TryGetValue(page, out var byLine))
            {
                foreach (var (line, html) in byLine)
                {
                    var end = FenceEnd(line);
                    var fence = lines[end];
                    var newline = fence.Groups["ending"].Value;
                    if (newline.Length == 0) newline = lines[end - 1].Groups["ending"].Value;
                    edits.Add((fence.Index + fence.Groups["text"].Length, 0, newline + newline + html.Replace("\n", newline, StringComparison.Ordinal)));
                }
            }

            var updated = original;
            // At a shared offset remove the previous association before inserting its replacement.
            foreach (var edit in edits.OrderByDescending(edit => edit.Offset).ThenByDescending(edit => edit.Length))
            {
                updated = updated.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
            }

            WritePage(page, original, updated);
        }
    }

    private void UpdateDocfxConfiguration()
    {
        var config = PsJson.Parse(System.IO.File.ReadAllText(_configPath));
        var build = P(config, "build");
        if (!T(build) || build is not JsonObject buildObject)
        {
            throw new InvalidOperationException("docfx.json requires build configuration.");
        }

        var resources = Arr(P(build, "resource"));
        if (!resources.Any(resource => Regex.IsMatch(JsonCompress(resource), @"run-actions/\*\*", RegexOptions.IgnoreCase)))
        {
            var updatedResources = NodeArray(resources.Where(resource => resource is not null));
            updatedResources.Add(new JsonObject { ["files"] = StrArray(["run-actions/**"]) });
            SetOrdered(buildObject, "resource", updatedResources);
        }

        // Compose with an existing modern main.js rather than overriding its default export/start hook (e.g. Context7).
        // DocFX supplies the embedded default when template is omitted. Keep that base when adding our overlay,
        // including sites previously written as [null, overlay].
        var templates = Arr(P(build, "template"));
        var templatesChanged = templates.Any(template => template is null);
        if (templatesChanged)
        {
            templates = [JsonValue.Create("default"), .. templates.Where(template => template is not null && !Eq(template, "default"))];
        }

        string? main = null;
        foreach (var template in templates)
        {
            var candidate = Path.Combine(_workspace, $"{S(template)}/public/main.js");
            if (System.IO.File.Exists(candidate)) main = candidate;
        }

        if (main is null)
        {
            main = Path.Combine(_workspace, "templates/modern/public/main.js");
            WriteChanged(main, "export default {};\n");
            if (!templates.Any(template => Eq(template, "templates/modern")))
            {
                templates = [.. templates, JsonValue.Create("templates/modern")];
                templatesChanged = true;
            }
        }

        var msStyle = templates.Where(template => Eq(template, "templates/ms-style")).ToList();
        if (msStyle.Count > 0)
        {
            var reordered = templates.Where(template => !Eq(template, "templates/ms-style")).Concat(msStyle).ToList();
            if (!string.Equals(string.Join("\0", reordered.Select(S)), string.Join("\0", templates.Select(S)), StringComparison.OrdinalIgnoreCase))
            {
                templates = reordered;
                templatesChanged = true;
            }
        }

        if (templatesChanged) SetOrdered(buildObject, "template", NodeArray(templates));
        AssertRepositoryPath(main);
        var mainText = System.IO.File.ReadAllText(main);
        if (!mainText.Contains("import './run-actions.js';", StringComparison.Ordinal))
        {
            WriteChanged(main, mainText + "\nimport './run-actions.js';\n");
        }

        WriteChanged(Path.Combine(Path.GetDirectoryName(main)!, "run-actions.js"),
            System.IO.File.ReadAllText(Path.Combine(_scriptsDirectory, "..", "assets", "run-actions.js")));
        WriteChanged(_configPath, Json(config) + "\n");
    }

    private void WriteManifest(List<NormalizedRunActionExample> examplesToProcess, List<JsonObject> manifestEntries)
    {
        IEnumerable<JsonNode?> entries = manifestEntries;
        if (_uidScope is not null && _oldManifestDoc is not null && T(P(_oldManifestDoc, "examples")))
        {
            // Preserve existing manifest entries for out-of-scope examples while replacing in-scope entries atomically.
            var processedIds = new HashSet<string>(examplesToProcess.Select(ex => ex.Id), StringComparer.Ordinal);
            var merged = new List<JsonNode?>();
            foreach (var old in Arr(P(_oldManifestDoc, "examples")))
            {
                var oldExampleId = Has(old, "exampleId") && T(P(old, "exampleId")) ? S(P(old, "exampleId")) : null;
                var oldUid = Has(old, "uid") && T(P(old, "uid")) ? S(P(old, "uid")) : null;
                var oldId = Has(old, "id") && T(P(old, "id")) ? S(P(old, "id")) : null;
                var replaced = (oldExampleId is not null && _uidScope.SelectedExampleIdSet.Contains(oldExampleId)) ||
                               (oldUid is not null && _uidScope.SelectedUidSet.Contains(oldUid)) ||
                               (oldId is not null && processedIds.Contains(oldId));
                if (!replaced) merged.Add(old);
            }

            merged.AddRange(manifestEntries);
            entries = merged;
        }

        var sorted = entries.OrderBy(entry => P(entry, "id") is null ? null : S(P(entry, "id")), StringComparer.OrdinalIgnoreCase);
        WriteAtomicChanged(_manifestPath, Json(new JsonObject { ["schemaVersion"] = 1, ["examples"] = NodeArray(sorted) }) + "\n");
    }

    private JsonObject BuildSummary(
        List<JsonObject> results,
        HashSet<string>? verifyTargetIds,
        int exitCode,
        bool manifestPreserved,
        int failedTotal,
        int unresolvedTotal,
        int verificationExecuted,
        int verificationReused,
        int verificationFailed)
    {
        var skippedByCategory = new JsonObject();
        foreach (var r in results)
        {
            if (Eq(r["coverage"], "Unresolved") && T(r["category"]))
            {
                var category = S(r["category"]);
                skippedByCategory[category] = (int?)skippedByCategory[category] + 1 ?? 1;
            }
        }

        int Count(string transport, params string[] sources) =>
            results.Count(r => Eq(r[transport], "Verified") && sources.Any(source => Eq(r[$"{transport}VerificationSource"], source)));
        var freshNative = Count("native", "executed");
        var freshDocker = Count("docker", "executed");
        var reusedNative = Count("native", "reused");
        var reusedDocker = Count("docker", "reused");
        var cachedNative = Count("native", "cached");
        var cachedDocker = Count("docker", "cached");
        var nativeVerified = freshNative + reusedNative;
        var dockerVerified = freshDocker + reusedDocker;
        var cachedVerified = results.Count(r =>
            (Eq(r["native"], "Verified") && Eq(r["nativeVerificationSource"], "cached")) ||
            (Eq(r["docker"], "Verified") && Eq(r["dockerVerificationSource"], "cached")));
        var verifiedCount = _o.Verify switch
        {
            RunActionVerify.None => 0,
            RunActionVerify.Native => nativeVerified,
            RunActionVerify.Docker => dockerVerified,
            _ => results.Count(r =>
                (Eq(r["native"], "Verified") && (Eq(r["nativeVerificationSource"], "executed") || Eq(r["nativeVerificationSource"], "reused"))) ||
                (Eq(r["docker"], "Verified") && (Eq(r["dockerVerificationSource"], "executed") || Eq(r["dockerVerificationSource"], "reused"))))
        };
        var verifyScope = _o.Verify == RunActionVerify.None ? "none"
            : _uidScope is not null ? "uid"
            : verifyTargetIds is not null ? "id"
            : _o.VerifyChanged ? "changed"
            : "all";
        var requested = _o.Verify != RunActionVerify.None;
        return new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mode"] = requested ? "verify" : "generate",
            ["scopeMode"] = _uidScope is null ? "repository" : "uid",
            ["selectedUids"] = StrArray(_uidScope?.CanonicalSelectors ?? []),
            ["exitCode"] = exitCode,
            ["failureReason"] = null,
            ["verifyScope"] = verifyScope,
            ["verificationRequested"] = requested,
            ["manifestPreserved"] = manifestPreserved,
            ["total"] = results.Count,
            ["generated"] = results.Count(r => Eq(r["status"], "generated")),
            ["unchanged"] = results.Count(r => Eq(r["status"], "unchanged")),
            ["verified"] = verifiedCount,
            ["cachedVerified"] = cachedVerified,
            ["failed"] = failedTotal,
            ["unresolved"] = unresolvedTotal,
            ["intrinsic"] = results.Count(r => Eq(r["coverage"], "Intrinsically non-executable")),
            ["skipped-by-category"] = skippedByCategory,
            ["verification"] = new JsonObject
            {
                ["requested"] = requested,
                ["transportOnly"] = true,
                ["behavioralVerification"] = "not-evaluated",
                ["nativeVerified"] = nativeVerified,
                ["dockerVerified"] = dockerVerified,
                ["freshNativeVerified"] = freshNative,
                ["freshDockerVerified"] = freshDocker,
                ["reusedNativeVerified"] = reusedNative,
                ["reusedDockerVerified"] = reusedDocker,
                ["cachedNativeVerified"] = cachedNative,
                ["cachedDockerVerified"] = cachedDocker,
                ["executed"] = verificationExecuted,
                ["reused"] = verificationReused,
                ["failed"] = verificationFailed,
                ["maxParallel"] = _effectiveNativeParallel,
                ["maxDockerParallel"] = _effectiveDockerParallel
            },
            ["examples"] = NodeArray(results)
        };
    }
}
