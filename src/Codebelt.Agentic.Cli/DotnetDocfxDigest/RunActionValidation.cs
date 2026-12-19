using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.PsValue;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed partial class DocfxRunActionGenerator
{
    private const string DefaultXunitPin = "xunit.v3@4.0.3";

    private RunActionProcessResult? RunGit(string repositoryRoot, IReadOnlyList<string> arguments)
    {
        try
        {
            return RunActionProcesses.Run("git", ["-C", repositoryRoot, .. arguments], null, TimeSpan.FromMinutes(1), _host.Environment, _cancellationToken);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? GetValidationReceiptPath(string exampleId, string candidateSourceSha256, string recipeSha256)
    {
        if (_evidenceDirectory is null)
        {
            return null;
        }

        var key = Hash($"{_configHash}|{exampleId}|{candidateSourceSha256}|{recipeSha256}")[..24].ToLowerInvariant();
        return Path.Combine(_evidenceDirectory, $"validation-{_configHash}-{key}.json");
    }

    private static List<string> NonBlankUnique(JsonNode? values) =>
        Unique(Arr(values).Where(value => !string.IsNullOrWhiteSpace(S(value))).Select(S));

    private RunActionCandidate BuildCandidateRecipeAndSource(NormalizedRunActionExample example)
    {
        var existing = FindMatchingRecipe(example);
        var category = S(P(example.Classification, "category"));
        var isHost = string.Equals(category, "host-blocking", StringComparison.OrdinalIgnoreCase) ||
                     (existing is not null && (Eq(P(existing, "mode"), "host") || Has(existing, "hostHarness")));
        string candidateSource;
        if (isHost)
        {
            candidateSource = example.Source;
        }
        else if (T(P(example.Classification, "candidateSource")))
        {
            candidateSource = Normalize(S(P(example.Classification, "candidateSource")));
        }
        else
        {
            candidateSource = example.Source;
        }
        var candidateHash = Hash(candidateSource);
        var candidateWsHash = Hash(CanonicalizeWhitespace(candidateSource));
        var converted = !string.Equals(candidateSource, example.Source, StringComparison.Ordinal);
        var deps = Arr(example.Dependencies["dependsOn"]).Select(S).ToList();
        var exampleSdk = S(example.Dependencies["sdk"]);
        var existingManifest = P(existing, "manifest");

        JsonObject recipe;
        string mode;
        string framework;
        string sdk;
        List<string> frameworkReferences;
        if (isHost)
        {
            var existingHarness = P(existing, "hostHarness");
            if (_o.FrameworkExplicit)
            {
                framework = _o.Framework;
            }
            else if (Has(existing, "hostHarness") && T(existingHarness) && T(P(existingHarness, "framework")))
            {
                framework = S(P(existingHarness, "framework"));
            }
            else if (T(existingManifest) && T(P(existingManifest, "framework")))
            {
                framework = S(P(existingManifest, "framework"));
            }
            else
            {
                framework = _o.Framework;
            }
            JsonObject harness;
            if (Has(existing, "hostHarness") && T(existingHarness) && existingHarness is JsonObject harnessObject)
            {
                harness = new JsonObject();
                foreach (var (key, value) in harnessObject) harness[key] = Copy(value);
                SetOrdered(harness, "framework", framework);
            }
            else
            {
                harness = new JsonObject
                {
                    ["sdk"] = T(example.Dependencies["sdk"]) ? exampleSdk : "Microsoft.NET.Sdk.Web",
                    ["framework"] = framework,
                    ["dependsOn"] = StrArray(deps),
                    ["probePath"] = "/",
                    ["probeMethod"] = "GET",
                    ["timeoutSeconds"] = Math.Min(Math.Max(_o.TimeoutSeconds, 5), 30)
                };
            }

            recipe = new JsonObject
            {
                ["uid"] = Str(example.Uid),
                ["exampleId"] = example.ExampleId,
                ["fenceOrdinal"] = example.FenceOrdinal,
                ["sourceSha256"] = candidateHash,
                ["whitespaceSha256"] = candidateWsHash,
                ["mode"] = "host",
                ["hostHarness"] = harness
            };
            mode = "host";
            sdk = T(example.Dependencies["sdk"]) ? exampleSdk : "Microsoft.NET.Sdk.Web";
            frameworkReferences = [];
        }
        else
        {
            mode = example.IsTest || Eq(P(example.Classification, "suggestedMode"), "test") ? "test" : "console";
            if (deps.Count == 0 && T(existingManifest) && T(P(existingManifest, "dependsOn")))
            {
                deps = Arr(P(existingManifest, "dependsOn")).Select(S).ToList();
            }

            if (mode == "test" && !deps.Any(dep => dep.StartsWith("xunit.v3@", StringComparison.OrdinalIgnoreCase)))
            {
                deps = [.. deps, DefaultXunitPin];
            }

            if (_o.FrameworkExplicit)
            {
                framework = _o.Framework;
            }
            else if (T(existingManifest) && T(P(existingManifest, "framework")))
            {
                framework = S(P(existingManifest, "framework"));
            }
            else
            {
                framework = _o.Framework;
            }
            sdk = T(example.Dependencies["sdk"]) ? exampleSdk : "Microsoft.NET.Sdk";
            frameworkReferences = NonBlankUnique(example.Dependencies["frameworkReferences"]);
            if (T(existingManifest))
            {
                if (T(P(existingManifest, "sdk"))) sdk = S(P(existingManifest, "sdk"));
                if (T(P(existingManifest, "frameworkReferences"))) frameworkReferences = NonBlankUnique(P(existingManifest, "frameworkReferences"));
            }

            var manifest = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["mode"] = mode,
                ["framework"] = framework,
                ["dependsOn"] = StrArray(deps)
            };
            if (sdk.Length > 0 && !string.Equals(sdk, "Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase)) manifest["sdk"] = sdk;
            if (frameworkReferences.Count > 0) manifest["frameworkReferences"] = StrArray(frameworkReferences);
            recipe = new JsonObject
            {
                ["uid"] = Str(example.Uid),
                ["exampleId"] = example.ExampleId,
                ["fenceOrdinal"] = example.FenceOrdinal,
                ["sourceSha256"] = candidateHash,
                ["whitespaceSha256"] = candidateWsHash,
                ["manifest"] = manifest
            };
        }

        return new RunActionCandidate
        {
            Mode = mode,
            Framework = framework,
            IsHost = isHost,
            Converted = converted,
            CandidateSource = candidateSource,
            CandidateSourceSha256 = candidateHash,
            CandidateWhitespaceSha256 = candidateWsHash,
            DependsOn = deps,
            Sdk = sdk,
            FrameworkReferences = frameworkReferences,
            Recipe = recipe,
            RecipeSha256 = Hash(JsonCompress(recipe))
        };
    }

    /// <summary><c>$ordered[key] = value</c>: replaces in place when present, appends otherwise.</summary>
    private static void SetOrdered(JsonObject target, string key, JsonNode? value)
    {
        var existingKey = target.Select(pair => pair.Key).FirstOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
        target[existingKey ?? key] = value;
    }

    /// <summary><c>Add-Member -Force</c>: removes an existing member and appends the new value last.</summary>
    private static void AddMemberForce(JsonObject target, string key, JsonNode? value)
    {
        var existingKey = target.Select(pair => pair.Key).FirstOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
        if (existingKey is not null) target.Remove(existingKey);
        target[key] = value;
    }

    private static JsonObject AmbiguousSelector(string flag, string selector, List<NormalizedRunActionExample> targets) => new()
    {
        ["schemaVersion"] = 2,
        [flag] = false,
        ["reasonCode"] = "ambiguous-multi-fence-uid",
        ["selector"] = selector,
        ["candidates"] = StrArray(targets.Select(target => target.ExampleId)),
        ["message"] = $"Multiple fences share UID '{selector}'. Pass an explicit stable exampleId such as '{targets[0].ExampleId}'."
    };

    // ---------------------------------------------------------------------------------------------
    // MODE 5: --validate-run-action <uid>
    // ---------------------------------------------------------------------------------------------
    private int RunValidate()
    {
        var selector = _o.ValidateRunAction!;
        var targets = SelectTargetExamples(selector);
        if (targets.Count == 0)
        {
            WriteJson(new JsonObject { ["schemaVersion"] = 2, ["validated"] = false, ["reasonCode"] = "example-not-found", ["selector"] = selector });
            return 3;
        }

        if (targets.Count > 1)
        {
            WriteJson(AmbiguousSelector("validated", selector, targets));
            return 3;
        }

        var target = targets[0];
        var plan = GetEffectivePlanEntry(target);
        if (T(target.ContextError) || T(P(target.Raw, "source")) || (!T(plan["convertible"]) && !Eq(plan["suggestedMode"], "host")))
        {
            WriteJson(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["validated"] = false,
                ["exampleId"] = target.ExampleId,
                ["uid"] = Str(target.Uid),
                ["fenceOrdinal"] = target.FenceOrdinal,
                ["id"] = target.Id,
                ["category"] = Copy(plan["category"]),
                ["reasonCode"] = Copy(plan["reasonCode"]),
                ["convertible"] = false,
                ["blockingConstruct"] = Copy(plan["blockingConstruct"]),
                ["blockingLine"] = Copy(plan["blockingLine"]),
                ["manualHarness"] = Copy(plan["manualHarness"])
            });
            return 1;
        }

        if (!T(target.Dependencies["preflightPassed"]))
        {
            WriteJson(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["validated"] = false,
                ["exampleId"] = target.ExampleId,
                ["uid"] = Str(target.Uid),
                ["fenceOrdinal"] = target.FenceOrdinal,
                ["id"] = target.Id,
                ["category"] = Copy(plan["category"]),
                ["reasonCode"] = "dependency-preflight-failed",
                ["dependsOn"] = Copy(target.Dependencies["dependsOn"]),
                ["errors"] = Copy(target.Dependencies["errors"])
            });
            return 1;
        }

        var candidate = BuildCandidateRecipeAndSource(target);
        var receiptPath = GetValidationReceiptPath(target.ExampleId, candidate.CandidateSourceSha256, candidate.RecipeSha256);
        if (receiptPath is not null && File.Exists(receiptPath))
        {
            try
            {
                File.Delete(receiptPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup of stale validation receipt before re-validating.
            }
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-validate-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);
        var outcome = new ValidationOutcome();
        try
        {
            if (candidate.IsHost)
            {
                ValidateHost(candidate, tempDir, outcome);
            }
            else
            {
                ValidateStandalone(candidate, tempDir, outcome);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup of temporary validation directory.
            }
        }

        var passed = outcome.FailReason is null;
        if (passed && receiptPath is not null)
        {
            var receipt = new JsonObject
            {
                ["schemaVersion"] = 2,
                ["validatedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["exampleId"] = target.ExampleId,
                ["uid"] = Str(target.Uid),
                ["fenceOrdinal"] = target.FenceOrdinal,
                ["originalSourceSha256"] = target.SourceSha256,
                ["candidateSourceSha256"] = candidate.CandidateSourceSha256,
                ["recipeSha256"] = candidate.RecipeSha256,
                ["mode"] = candidate.Mode,
                ["framework"] = candidate.Framework,
                ["passed"] = true
            };
            AtomicFile.WriteAllText(receiptPath, JsonCompress(receipt), pending =>
            {
                if (!_isWindowsHost) RunActionEvidenceCache.RestrictToOwner(pending);
            });
        }

        WriteJson(new JsonObject
        {
            ["schemaVersion"] = 2,
            ["validated"] = passed,
            ["exampleId"] = target.ExampleId,
            ["uid"] = Str(target.Uid),
            ["fenceOrdinal"] = target.FenceOrdinal,
            ["id"] = target.Id,
            ["category"] = Copy(plan["category"]),
            ["reasonCode"] = passed ? "validated" : outcome.FailReason,
            ["mode"] = candidate.Mode,
            ["framework"] = candidate.Framework,
            ["converted"] = candidate.Converted,
            ["sourceSha256"] = target.SourceSha256,
            ["candidateSourceSha256"] = candidate.CandidateSourceSha256,
            ["recipeSha256"] = candidate.RecipeSha256,
            ["dependsOn"] = StrArray(candidate.DependsOn),
            ["exitCode"] = outcome.ExitCode,
            ["timedOut"] = outcome.TimedOut,
            ["stdout"] = outcome.StdOut.TrimEnd('\r', '\n'),
            ["stderr"] = outcome.StdErr.TrimEnd('\r', '\n')
        });
        return passed ? 0 : 1;
    }

    private sealed class ValidationOutcome
    {
        public string StdOut { get; set; } = string.Empty;
        public string StdErr { get; set; } = string.Empty;
        public int ExitCode { get; set; } = -1;
        public bool TimedOut { get; set; }
        public string? FailReason { get; set; }
    }

    private void ValidateHost(RunActionCandidate candidate, string tempDir, ValidationOutcome outcome)
    {
        var harness = candidate.Recipe["hostHarness"];
        var hostFramework = Or(harness, "framework", candidate.Framework);
        if (IsNetFrameworkTfm(hostFramework) && !_isWindowsHost)
        {
            outcome.ExitCode = 1;
            outcome.StdErr = $"Framework '{hostFramework}' targets .NET Framework and is only supported natively on Windows.";
            outcome.FailReason = "windows-required-for-netframework";
            return;
        }

        var pair = DocfxRunActionScriptPairs.HostPair(
            candidate.CandidateSource,
            hostFramework,
            Or(harness, "sdk", "Microsoft.NET.Sdk.Web"),
            T(P(harness, "dependsOn")) ? Arr(P(harness, "dependsOn")).Select(S).ToList() : [],
            P(harness, "probePath") is not null ? S(P(harness, "probePath")) : "/",
            Or(harness, "probeMethod", "GET"),
            Or(harness, "timeoutSeconds", Math.Min(_o.TimeoutSeconds, 30)),
            Or(harness, "expectedStatusCode", 0),
            Or(harness, "expectedBodyContains", string.Empty),
            Or(harness, "startupDelayMs", 1000),
            _o.CsrunImage);
        var hostScript = Path.Combine(tempDir, "validate-host.ps1");
        File.WriteAllText(hostScript, Normalize(pair.Native), new UTF8Encoding(false));
        var run = RunActionProcesses.Run(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-File", hostScript],
            tempDir,
            TimeSpan.FromSeconds(_o.TimeoutSeconds),
            RunActionProcesses.CreateDotnetBuildEnvironment(_host.Environment),
            _cancellationToken);
        if (run.Cancelled) throw new OperationCanceledException(_cancellationToken);
        outcome.TimedOut = run.TimedOut;
        outcome.ExitCode = run.ExitCode;
        outcome.StdOut = run.StdOut;
        outcome.StdErr = run.StdErr;
        if (run.TimedOut) outcome.FailReason = "execution-timeout";
        else if (run.ExitCode != 0) outcome.FailReason = "host-execution-failed";
        else if (string.IsNullOrWhiteSpace(run.StdOut)) outcome.FailReason = "empty-host-output";
    }

    // Validate strictly from the saved recipe manifest so validation matches what csrun will execute.
    private void ValidateStandalone(RunActionCandidate candidate, string tempDir, ValidationOutcome outcome)
    {
        var manifest = candidate.Recipe["manifest"];
        var mode = S(P(manifest, "mode"));
        var framework = Or(manifest, "framework", candidate.Framework);
        var sdk = Or(manifest, "sdk", "Microsoft.NET.Sdk");
        var deps = T(P(manifest, "dependsOn")) ? Arr(P(manifest, "dependsOn")).Select(S).ToList() : [];
        var frameworkReferences = T(P(manifest, "frameworkReferences")) ? Arr(P(manifest, "frameworkReferences")).Select(S).ToList() : [];
        var isNetFramework = IsNetFrameworkTfm(framework);

        string? invalidManifest = null;
        if (!string.Equals(sdk, "Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase) && !string.Equals(sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
        {
            invalidManifest = $"Unsupported csrun manifest sdk: {sdk}";
        }
        else if (string.Equals(mode, "console", StringComparison.OrdinalIgnoreCase) && frameworkReferences.Count > 0 &&
                 (frameworkReferences.Any(reference => !string.Equals(reference, "Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase)) ||
                  !string.Equals(sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)))
        {
            invalidManifest = "Console manifest frameworkReferences only supports Microsoft.AspNetCore.App with sdk Microsoft.NET.Sdk.Web.";
        }

        if (invalidManifest is not null)
        {
            outcome.ExitCode = 1;
            outcome.StdErr = invalidManifest;
            outcome.FailReason = "invalid-manifest";
            return;
        }

        if (isNetFramework && !_isWindowsHost)
        {
            outcome.ExitCode = 1;
            outcome.StdErr = $"Framework '{framework}' targets .NET Framework and is only supported natively on Windows.";
            outcome.FailReason = "windows-required-for-netframework";
            return;
        }

        var isTest = string.Equals(mode, "test", StringComparison.OrdinalIgnoreCase);
        var artifactsDir = Path.Combine(tempDir, "artifacts");
        string buildTarget;
        if (isNetFramework || (isTest && frameworkReferences.Count > 0))
        {
            var itemLines = deps.Select(dep =>
            {
                var parts = dep.Split('@', 2);
                return $"    <PackageReference Include=\"{SecurityElement.Escape(parts[0])}\" Version=\"[{SecurityElement.Escape(parts.Length > 1 ? parts[1] : string.Empty)}]\" />";
            }).ToList();
            if (isNetFramework && !deps.Any(dep => dep.StartsWith("Microsoft.NETFramework.ReferenceAssemblies@", StringComparison.OrdinalIgnoreCase)))
            {
                itemLines.Add("    <PackageReference Include=\"Microsoft.NETFramework.ReferenceAssemblies\" Version=\"[1.0.3]\" PrivateAssets=\"All\" />");
            }

            itemLines.AddRange(frameworkReferences.Select(reference => $"    <FrameworkReference Include=\"{SecurityElement.Escape(reference)}\" />"));
            var itemGroup = itemLines.Count > 0 ? "\n  <ItemGroup>\n" + string.Join("\n", itemLines) + "\n  </ItemGroup>" : string.Empty;
            var extraProperties = isNetFramework
                ? new List<string> { "    <LangVersion>latest</LangVersion>", "    <WarningsAsErrors>NU1603;NU1605</WarningsAsErrors>" }
                : ["    <PublishAot>false</PublishAot>"];
            if (isTest) extraProperties.Add("    <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>");
            var csproj = $"<Project Sdk=\"{sdk}\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>{framework}</TargetFramework>\n    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n{string.Join("\n", extraProperties)}\n  </PropertyGroup>{itemGroup}\n</Project>\n";
            buildTarget = Path.Combine(tempDir, "candidate.csproj");
            File.WriteAllText(buildTarget, csproj, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tempDir, "Program.cs"), candidate.CandidateSource + "\n", new UTF8Encoding(false));
        }
        else
        {
            // Build the file-based app separately from execution so compiler warnings never masquerade as program stdout.
            var header = new List<string> { $"#:property TargetFramework={framework}", "#:property PublishAot=false" };
            if (string.Equals(sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)) header.Add("#:sdk Microsoft.NET.Sdk.Web");
            header.AddRange(deps.Select(pin => $"#:package {pin}"));
            buildTarget = Path.Combine(tempDir, "candidate.cs");
            File.WriteAllText(buildTarget, string.Join("\n", header) + "\n\n" + candidate.CandidateSource + "\n", new UTF8Encoding(false));
        }

        var buildEnv = RunActionProcesses.CreateDotnetBuildEnvironment(_host.Environment, suppressCliNoise: true);

        var build = RunActionProcesses.Run("dotnet", RunActionProcesses.CreateDotnetBuildArguments(buildTarget, artifactsDir), tempDir,
            TimeSpan.FromSeconds(Math.Max(_o.TimeoutSeconds, 60)), buildEnv, _cancellationToken);
        if (build.Cancelled) throw new OperationCanceledException(_cancellationToken);
        if (build.TimedOut)
        {
            outcome.TimedOut = true;
            outcome.ExitCode = 124;
            outcome.StdErr = (build.StdOut + "\n" + build.StdErr).Trim();
            outcome.FailReason = "execution-timeout";
            return;
        }

        if (build.ExitCode != 0)
        {
            outcome.ExitCode = build.ExitCode;
            outcome.StdErr = (build.StdOut + "\n" + build.StdErr).Trim();
            outcome.FailReason = "build-failed";
            return;
        }

        var targetFileName = isNetFramework ? "candidate.exe" : "candidate.dll";
        var builtTarget = Directory.Exists(artifactsDir)
            ? Directory.EnumerateFiles(artifactsDir, targetFileName, SearchOption.AllDirectories)
                .Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            : null;
        if (builtTarget is null)
        {
            outcome.ExitCode = 1;
            outcome.FailReason = "build-output-missing";
            return;
        }

        var arguments = new List<string>();
        if (!isNetFramework) arguments.Add(builtTarget);
        if (isTest) arguments.AddRange(["--show-live-output", "on", "--progress", "off", "--no-banner"]);
        var run = RunActionProcesses.Run(isNetFramework ? builtTarget : "dotnet", arguments, tempDir, TimeSpan.FromSeconds(_o.TimeoutSeconds), _host.Environment, _cancellationToken);
        if (run.Cancelled) throw new OperationCanceledException(_cancellationToken);
        outcome.TimedOut = run.TimedOut;
        outcome.ExitCode = run.ExitCode;
        outcome.StdOut = run.StdOut;
        outcome.StdErr = run.StdErr;
        if (run.TimedOut)
        {
            outcome.FailReason = "execution-timeout";
        }
        else if (run.ExitCode != 0)
        {
            outcome.FailReason = "run-failed";
        }
        else if (string.Equals(mode, "console", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(run.StdOut))
        {
            outcome.FailReason = "empty-console-output";
        }
        else if (isTest && AssertCsrunTestOutput(run.StdOut) is { } assertion)
        {
            outcome.FailReason = "test-assertion-failed";
            outcome.StdErr = (outcome.StdErr + "\n" + assertion).Trim();
        }
    }

    /// <summary>Requires exactly one completed xUnit summary with at least one test, all passed, none failed or skipped.</summary>
    internal static string? AssertCsrunTestOutput(string output)
    {
        var lines = Regex.Split(output, @"\r?\n", RegexOptions.None, TimeSpan.FromSeconds(5));
        var headers = lines.Where(line => Regex.IsMatch(line, @"^Test run summary: Passed! - .+\)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5))).ToList();
        if (headers.Count != 1)
        {
            return "Expected exactly one completed xUnit test summary.";
        }

        var headerIndex = Array.IndexOf(lines, headers[0]);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(headerIndex + 1).Take(4))
        {
            var match = Regex.Match(line, @"^\s*(total|failed|succeeded|skipped):\s*(\d+)\s*$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
            if (match.Success) counts[match.Groups[1].Value] = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (counts.Count != 4)
        {
            return "The xUnit test summary counts are incomplete or ambiguous.";
        }

        var total = counts["total"];
        var passed = counts["succeeded"];
        return total < 1 || passed < 1 || counts["failed"] != 0 || counts["skipped"] != 0 || passed != total
            ? "Tests must execute at least once, all pass, and none fail or skip."
            : null;
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 6: --apply-run-action <uid>
    // ---------------------------------------------------------------------------------------------
    private int RunApply()
    {
        var selector = _o.ApplyRunAction!;
        var targets = SelectTargetExamples(selector);
        if (targets.Count == 0)
        {
            WriteJson(new JsonObject { ["schemaVersion"] = 2, ["applied"] = false, ["reasonCode"] = "example-not-found", ["selector"] = selector });
            return 3;
        }

        if (targets.Count > 1)
        {
            WriteJson(AmbiguousSelector("applied", selector, targets));
            return 3;
        }

        var target = targets[0];
        if (T(target.ContextError) || T(P(target.Raw, "source")))
        {
            WriteJson(new JsonObject { ["schemaVersion"] = 2, ["applied"] = false, ["reasonCode"] = Copy(GetEffectivePlanEntry(target)["reasonCode"]) });
            return 1;
        }
        AssertRepositoryPath(target.File ?? string.Empty);
        var candidate = BuildCandidateRecipeAndSource(target);
        var receiptPath = GetValidationReceiptPath(target.ExampleId, candidate.CandidateSourceSha256, candidate.RecipeSha256);
        var validReceipt = false;
        if (receiptPath is not null && RunActionEvidenceCache.IsPrivateFile(receiptPath, _evidenceDirectory!))
        {
            try
            {
                var receipt = PsJson.Parse(File.ReadAllText(receiptPath));
                validReceipt = P(receipt, "passed") is JsonValue passedValue && passedValue.GetValueKind() == System.Text.Json.JsonValueKind.True &&
                               S(P(receipt, "exampleId")) == target.ExampleId &&
                               S(P(receipt, "candidateSourceSha256")) == candidate.CandidateSourceSha256 &&
                               S(P(receipt, "recipeSha256")) == candidate.RecipeSha256;
            }
            catch (Exception)
            {
                // Treat unreadable or malformed receipt files as unvalidated.
            }
        }

        if (!validReceipt)
        {
            WriteJson(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["applied"] = false,
                ["reasonCode"] = "validation-required",
                ["exampleId"] = target.ExampleId,
                ["uid"] = Str(target.Uid),
                ["fenceOrdinal"] = target.FenceOrdinal,
                ["expectedRecipeSha256"] = candidate.RecipeSha256,
                ["message"] = $"Refusing to apply before validation passes. Run --validate-run-action {target.ExampleId} first."
            });
            return 1;
        }

        // Surgically update ONLY the target fence if conversion changed the source.
        var fenceUpdated = false;
        if (candidate.Converted)
        {
            var file = target.File!;
            var originalText = File.ReadAllText(file);
            var lines = LineMatches(originalText);
            var openIndex = target.StartLine - 1;
            var closeIndex = openIndex + 1;
            while (closeIndex < lines.Count && !FenceLine.IsMatch(lines[closeIndex].Groups["text"].Value)) closeIndex++;
            if (closeIndex >= lines.Count)
            {
                throw new InvalidOperationException($"Unclosed C# fence in {file} starting at line {target.StartLine}.");
            }

            var newline = lines[openIndex].Groups["ending"].Value;
            if (newline.Length == 0) newline = "\n";
            var bodyStart = lines[openIndex].Index + lines[openIndex].Length;
            var bodyEnd = lines[closeIndex].Index;
            var replacement = candidate.CandidateSource.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal) + newline;
            var updatedText = originalText.Remove(bodyStart, bodyEnd - bodyStart).Insert(bodyStart, replacement);
            WritePage(file, originalText, updatedText);
            fenceUpdated = true;
        }

        // Atomically upsert the recipe in run-actions.settings.json without touching recipes matching other fences!
        var otherFenceHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in _normalizedExamples)
        {
            if (other.Uid == target.Uid && other.FenceOrdinal != target.FenceOrdinal) otherFenceHashes.Add(other.SourceSha256);
        }

        var settings = new List<JsonNode?>();
        var replaced = false;
        foreach (var recipe in _recipes)
        {
            var uid = S(P(recipe, "uid"));
            var hash = RecipeHash(recipe);
            var ordinal = RecipeOrdinal(recipe);
            // [string]$r.uid -ceq $target.uid: a recipe never matches an example without a UID.
            var sameUid = target.Uid is not null && uid == target.Uid;
            // Never overwrite an existing recipe that still matches a different fence!
            if (sameUid && ordinal is not null && ordinal != target.FenceOrdinal)
            {
                settings.Add(recipe);
                continue;
            }

            if (sameUid && ordinal is null && otherFenceHashes.Contains(hash) && hash != target.SourceSha256)
            {
                settings.Add(recipe);
                continue;
            }

            if (sameUid && ((ordinal is not null && ordinal == target.FenceOrdinal) || hash == target.SourceSha256 || hash == candidate.CandidateSourceSha256))
            {
                if (!replaced)
                {
                    settings.Add(candidate.Recipe);
                    replaced = true;
                }

                continue;
            }

            settings.Add(recipe);
        }

        if (!replaced) settings.Add(candidate.Recipe);
        WriteAtomicChanged(_settingsPath, Json(new JsonObject { ["examples"] = NodeArray(settings) }) + "\n");

        WriteJson(new JsonObject
        {
            ["schemaVersion"] = 2,
            ["applied"] = true,
            ["exampleId"] = target.ExampleId,
            ["uid"] = Str(target.Uid),
            ["fenceOrdinal"] = target.FenceOrdinal,
            ["file"] = Str(target.File),
            ["settingsPath"] = _settingsPath,
            ["fenceUpdated"] = fenceUpdated,
            ["sourceSha256"] = candidate.CandidateSourceSha256,
            ["recipeSha256"] = candidate.RecipeSha256
        });
        return 0;
    }

    private static readonly Regex LinePattern = new(@"(?<text>[^\r\n]*)(?<ending>\r\n|\n|\r|$)", RegexOptions.None, TimeSpan.FromSeconds(5));
    private static readonly Regex FenceLine = new(@"^\s*```", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    private static List<Match> LineMatches(string text) => LinePattern.Matches(text).ToList();
}
