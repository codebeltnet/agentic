using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.DotnetTest;

internal static class MigrationVerification
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static async Task<VerifyOutput> VerifyAsync(
        string repoRoot,
        string projectPath,
        string? expectedWebPattern,
        string? expectedApplicationPattern,
        TimeSpan timeout,
        Action<string>? onPhase,
        CancellationToken token)
    {
        var repoRootPath = Path.GetFullPath(repoRoot);
        onPhase?.Invoke("inspecting selected project");
        var inspection = await TestInspection.InspectAsync(
            repoRootPath,
            projectPath,
            expectedWebPattern,
            expectedApplicationPattern,
            maxParallel: 1,
            timeout,
            onProgress: null,
            token);
        var report = inspection.Report["projects"]!.AsArray()[0]!.AsObject();
        var inspectorExit = inspection.PostconditionFailed ? 2 : 0;

        var violations = new List<Finding>();
        var warnings = new List<Finding>();

        foreach (var blockerNode in report["blockers"]!.AsArray())
        {
            var blocker = blockerNode!.GetValue<string>();
            var code = blocker switch
            {
                var b when b.Contains("still contains WebApplicationFactory", StringComparison.Ordinal) => "WAF-RETAINED",
                var b when b.Contains("constructs a replacement host", StringComparison.Ordinal) => "REPLACEMENT-HOST",
                var b when b.Contains("deprecated Blocking", StringComparison.Ordinal) => "BLOCKING-FIXTURE",
                var b when b.Contains("must explicitly use Managed", StringComparison.Ordinal) => "FIXTURE-MISSING",
                var b when b.Contains("does not dispose it through both", StringComparison.Ordinal) => "DISPOSAL-INCOMPLETE",
                var b when b.Contains("postcondition requires", StringComparison.Ordinal) => "PATTERN-MISSING",
                var b when b.Contains("cannot be applied because", StringComparison.Ordinal) => "ROLE-MISMATCH",
                _ => "INSPECTOR-BLOCKER",
            };
            violations.Add(new(code, blocker, "dotnet-test.cs inspect"));
        }

        // Laundered facade: wrapping/nesting/renaming WebApplicationFactory keeps Microsoft's host in charge.
        foreach (var declNode in report["inheritance"]!.AsArray())
        {
            var decl = declNode!.AsObject();
            var baseTypes = decl["baseTypes"]?.GetValue<string>() ?? string.Empty;
            if (Regex.IsMatch(baseTypes, @"\bWebApplicationFactory\s*<", RegexOptions.None, RegexTimeout))
            {
                var typeName = decl["type"]?.GetValue<string>() ?? string.Empty;
                var declPath = decl["path"]?.GetValue<string>() ?? string.Empty;
                var declLine = decl["line"]?.GetValue<int>() ?? 0;
                violations.Add(new(
                    "LAUNDERED-FACADE",
                    $"Type '{typeName}' still derives from WebApplicationFactory. Wrapping, nesting, or renaming the legacy factory keeps Microsoft's host in charge; the deliverable is that the Codebelt abstraction owns the host instead.",
                    $"{declPath}:{declLine}"));
            }
        }

        // Retained legacy packages.
        if (!string.IsNullOrWhiteSpace(expectedWebPattern))
        {
            foreach (var pkgNode in report["packageOwnership"]!.AsArray())
            {
                var pkg = pkgNode!.AsObject();
                var id = pkg["id"]?.GetValue<string>() ?? string.Empty;
                if (!string.Equals(id, "Microsoft.AspNetCore.Mvc.Testing", StringComparison.OrdinalIgnoreCase)) continue;
                var refOwner = pkg["referenceOwner"]?.GetValue<string>() ?? string.Empty;
                var verOwner = pkg["versionOwner"]?.GetValue<string>() ?? string.Empty;
                violations.Add(new(
                    "LEGACY-PACKAGE-RETAINED",
                    $"{id} is still referenced. It exists to supply WebApplicationFactory; keeping it after the migration leaves the replaced host one using directive away from returning.",
                    $"{refOwner} (version owner: {verOwner})"));
            }
        }

        // xUnit anchor breach checked offline against obj/project.assets.json.
        onPhase?.Invoke("checking xUnit anchor and repository churn");
        var projectFullPath = Path.IsPathRooted(projectPath) ? projectPath : Path.Combine(repoRootPath, projectPath);
        var assetsPath = Path.Combine(Path.GetDirectoryName(projectFullPath)!, "obj", "project.assets.json");
        string? anchorId = null;
        string? anchorVersion = null;
        int? anchorMajor = null;
        var anchorDeclared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(assetsPath))
        {
            try
            {
                using var assetsDoc = JsonDocument.Parse(await File.ReadAllTextAsync(assetsPath, Utf8NoBom, token));
                if (assetsDoc.RootElement.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Object)
                {
                    foreach (var targetProp in targets.EnumerateObject())
                    {
                        if (targetProp.Value.ValueKind != JsonValueKind.Object) continue;
                        foreach (var libProp in targetProp.Value.EnumerateObject())
                        {
                            var m = Regex.Match(libProp.Name, @"^Codebelt\.Extensions\.Xunit(?:\.App)?/(?<version>.+)$", RegexOptions.None, TimeSpan.FromSeconds(2));
                            if (!m.Success) continue;
                            if (!libProp.Value.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Object) continue;
                            foreach (var dep in deps.EnumerateObject())
                            {
                                if (!dep.Name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)) continue;
                                anchorId = libProp.Name.Split('/')[0];
                                anchorVersion = m.Groups["version"].Value;
                                anchorDeclared[dep.Name] = dep.Value.GetString() ?? string.Empty;
                            }
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                warnings.Add(new("XUNIT-ANCHOR-UNREADABLE", $"project.assets.json could not be parsed, so the xUnit anchor was not verified: {exception.Message}", assetsPath));
            }
        }

        if (anchorDeclared.Count > 0)
        {
            anchorMajor = GetMajorVersion(anchorDeclared.Values.First());
            foreach (var pkgNode in report["packageOwnership"]!.AsArray())
            {
                var pkg = pkgNode!.AsObject();
                var id = pkg["id"]?.GetValue<string>() ?? string.Empty;
                if (!id.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)) continue;
                var version = pkg["version"]?.GetValue<string>();
                var major = GetMajorVersion(version);
                if (major is null) continue;
                var verOwner = pkg["versionOwner"]?.GetValue<string>() ?? string.Empty;

                if (anchorDeclared.TryGetValue(id, out var expected))
                {
                    if (!string.Equals(version, expected, StringComparison.Ordinal))
                    {
                        violations.Add(new(
                            "XUNIT-ANCHOR-BREACH",
                            $"{id} is pinned to {version} but {anchorId} {anchorVersion} declares {expected}. An id the anchor names resolves 1:1 to the version it declares.",
                            verOwner));
                    }
                }
                else if (anchorMajor is not null && major.Value > anchorMajor.Value)
                {
                    violations.Add(new(
                        "XUNIT-ANCHOR-BREACH",
                        $"{id} is pinned to {version}, past major {anchorMajor} of the {anchorId} {anchorVersion} anchor. Newest-on-NuGet is not the ceiling; the Codebelt package has to move to the next xUnit generation first.",
                        verOwner));
                }
            }
        }
        else
        {
            warnings.Add(new(
                "XUNIT-ANCHOR-UNVERIFIED",
                "No restored Codebelt.Extensions.Xunit anchor was found, so xunit* versions were not bounded. Restore the project and rerun this gate to verify them.",
                assetsPath));
        }

        // Churn without conversion.
        var patternUsageCount = !string.IsNullOrWhiteSpace(expectedWebPattern)
            ? report["focusedWebApplicationTestFactoryUsages"]!.AsArray().Count + report["sharedWebApplicationTestUsages"]!.AsArray().Count
            : report["focusedApplicationTestFactoryUsages"]!.AsArray().Count + report["sharedApplicationTestUsages"]!.AsArray().Count;
        var projectRel = report["project"]!.GetValue<string>();
        var projectDirRel = Path.GetDirectoryName(projectRel)?.Replace('\\', '/');
        if (patternUsageCount == 0 && !string.IsNullOrWhiteSpace(projectDirRel))
        {
            var changed = new List<string>();
            try
            {
                var gitRes = await Git.RunAsync(repoRootPath, token, ["status", "--porcelain", "--", projectDirRel], probe: true);
                if (gitRes.Code == 0)
                {
                    foreach (var line in gitRes.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!Regex.IsMatch(line, @"[\\/](bin|obj)[\\/]")) changed.Add(line);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }

            if (changed.Count > 0)
            {
                violations.Add(new(
                    "CHURN-WITHOUT-CONVERSION",
                    $"{changed.Count} file(s) under the selected project changed, yet the target pattern appears zero times. Edits that rename, wrap, or reformat the existing host produce a reviewable diff without performing the migration.",
                    string.Join("; ", changed.Take(8))));
            }
        }

        var result = violations.Count == 0 ? "PASSED" : "FAILED";
        var expectation = !string.IsNullOrWhiteSpace(expectedWebPattern)
            ? $"{expectedWebPattern} ASP.NET Core web pattern"
            : $"{expectedApplicationPattern} console/worker application pattern";
        var role = report["role"]!.GetValue<string>();

        var sb = new StringBuilder();
        sb.AppendLine("================ DOTNET-TEST MIGRATION VERDICT ================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"project  : {projectRel}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"role     : {role}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"expected : {expectation}");
        if (anchorId is not null) sb.AppendLine(CultureInfo.InvariantCulture, $"anchor   : {anchorId} {anchorVersion} (xunit major {anchorMajor})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"result   : {result} ({violations.Count} violation(s), {warnings.Count} warning(s))");
        if (violations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("VIOLATIONS");
            for (var i = 0; i < violations.Count; i++)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {i + 1}. [{violations[i].Code}] {violations[i].Message}");
                sb.AppendLine(CultureInfo.InvariantCulture, $"     evidence: {violations[i].Evidence}");
            }
        }
        if (warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("WARNINGS");
            for (var i = 0; i < warnings.Count; i++)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {i + 1}. [{warnings[i].Code}] {warnings[i].Message}");
                sb.AppendLine(CultureInfo.InvariantCulture, $"     evidence: {warnings[i].Evidence}");
            }
        }
        sb.AppendLine("===============================================================");

        var declaredJson = new JsonObject();
        foreach (var (k, v) in anchorDeclared) declaredJson[k] = v;
        var violationsJson = new JsonArray();
        foreach (var v in violations) violationsJson.Add(new JsonObject { ["code"] = v.Code, ["message"] = v.Message, ["evidence"] = v.Evidence });
        var warningsJson = new JsonArray();
        foreach (var w in warnings) warningsJson.Add(new JsonObject { ["code"] = w.Code, ["message"] = w.Message, ["evidence"] = w.Evidence });

        var payload = new JsonObject
        {
            ["project"] = projectRel,
            ["role"] = role,
            ["expected"] = expectation,
            ["result"] = result,
            ["inspectorExitCode"] = inspectorExit,
            ["xunitAnchor"] = new JsonObject
            {
                ["id"] = anchorId,
                ["version"] = anchorVersion,
                ["major"] = anchorMajor,
                ["declared"] = declaredJson,
            },
            ["violations"] = violationsJson,
            ["warnings"] = warningsJson,
        };

        return new VerifyOutput(sb.ToString().TrimEnd(), payload, violations.Count > 0);
    }

    private static int? GetMajorVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var core = version.Split('-', 2)[0];
        var first = core.Split('.')[0];
        return int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private sealed record Finding(string Code, string Message, string Evidence);
    internal sealed record VerifyOutput(string VerdictText, JsonObject Payload, bool Failed);
}
