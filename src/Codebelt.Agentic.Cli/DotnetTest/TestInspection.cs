using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.DotnetTest;

internal static class TestInspection
{
    private static readonly Version ManagedFixtureFloor = new(11, 1, 0);
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static async Task<InspectionOutput> InspectAsync(
        string repoRoot,
        string? projectPath,
        string? expectedWebPattern,
        string? expectedApplicationPattern,
        int maxParallel,
        TimeSpan timeout,
        Action<int, int, int, int>? onProgress,
        CancellationToken token)
    {
        var repoRootPath = Path.GetFullPath(repoRoot);
        if (!Directory.Exists(repoRootPath))
        {
            throw new DirectoryNotFoundException($"Repository root not found: {repoRootPath}");
        }

        if (!string.IsNullOrWhiteSpace(expectedWebPattern) && string.IsNullOrWhiteSpace(projectPath))
            throw new InvalidOperationException("ExpectedWebPattern requires one selected ProjectPath so unrelated test projects cannot affect the postcondition.");
        if (!string.IsNullOrWhiteSpace(expectedApplicationPattern) && string.IsNullOrWhiteSpace(projectPath))
            throw new InvalidOperationException("ExpectedApplicationPattern requires one selected ProjectPath so unrelated test projects cannot affect the postcondition.");
        if (!string.IsNullOrWhiteSpace(expectedWebPattern) && !string.IsNullOrWhiteSpace(expectedApplicationPattern))
            throw new InvalidOperationException("ExpectedWebPattern and ExpectedApplicationPattern are mutually exclusive.");

        List<string> projects;
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            projects = Directory.EnumerateFiles(repoRootPath, "*.csproj", SearchOption.AllDirectories)
                .Where(p => !Regex.IsMatch(p, @"[\\/](bin|obj)[\\/]"))
                .Where(p =>
                {
                    var text = File.ReadAllText(p, Utf8NoBom);
                    var baseName = Path.GetFileNameWithoutExtension(p);
                    return Regex.IsMatch(baseName, @"(Tests?|FunctionalTests)$", RegexOptions.None, RegexTimeout)
                        || Regex.IsMatch(text, @"<IsTestProject>\s*true\s*</IsTestProject>|PackageReference[^>]+Include=""(?:xunit|xunit\.v3)""", RegexOptions.None, RegexTimeout);
                })
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            projects = [ResolveContainedPath(repoRootPath, projectPath)];
        }

        if (projects.Count == 0)
        {
            throw new InvalidOperationException($"No test projects were found under '{repoRootPath}'.");
        }

        foreach (var project in projects)
        {
            if (!string.Equals(Path.GetExtension(project), ".csproj", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Selected project is not a .csproj: {project}");
        }

        var reports = new JsonObject[projects.Count];
        var total = projects.Count;
        var completed = 0;
        var failed = 0;
        var active = 0;
        onProgress?.Invoke(total, 0, 0, 0);

        using var gate = new SemaphoreSlim(Math.Clamp(maxParallel, 1, 8));
        var tasks = projects.Select(async (project, index) =>
        {
            await gate.WaitAsync(token);
            var nowActive = Interlocked.Increment(ref active);
            onProgress?.Invoke(total, Volatile.Read(ref completed), Volatile.Read(ref failed), nowActive);
            try
            {
                reports[index] = await InspectProjectAsync(repoRootPath, project, expectedWebPattern, expectedApplicationPattern, timeout, token);
                var nowCompleted = Interlocked.Increment(ref completed);
                nowActive = Interlocked.Decrement(ref active);
                onProgress?.Invoke(total, nowCompleted, Volatile.Read(ref failed), nowActive);
            }
            catch
            {
                var nowFailed = Interlocked.Increment(ref failed);
                nowActive = Interlocked.Decrement(ref active);
                onProgress?.Invoke(total, Volatile.Read(ref completed), nowFailed, nowActive);
                throw;
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        var projectsArray = new JsonArray();
        var hasBlockers = false;
        foreach (var report in reports)
        {
            projectsArray.Add(report);
            if (report["blockers"]!.AsArray().Count > 0) hasBlockers = true;
        }

        var result = new JsonObject
        {
            ["repoRoot"] = repoRootPath,
            ["expectedWebPattern"] = expectedWebPattern,
            ["expectedApplicationPattern"] = expectedApplicationPattern,
            ["projectCount"] = reports.Length,
            ["projects"] = projectsArray,
        };

        var postconditionFailed = (!string.IsNullOrWhiteSpace(expectedWebPattern) || !string.IsNullOrWhiteSpace(expectedApplicationPattern)) && hasBlockers;
        return new InspectionOutput(result, postconditionFailed);
    }

    private static async Task<JsonObject> InspectProjectAsync(
        string repoRootPath,
        string project,
        string? expectedWebPattern,
        string? expectedApplicationPattern,
        TimeSpan timeout,
        CancellationToken token)
    {
        var projectDirectory = Path.GetDirectoryName(project)!;
        var properties = await GetEvaluatedPropertiesAsync(project, timeout, token);
        var sourceFiles = GetSourceFiles(projectDirectory);
        var sourceRecords = sourceFiles.Select(f =>
        {
            var text = File.ReadAllText(f, Utf8NoBom);
            var lines = text.Replace("\r\n", "\n").Split('\n');
            if (lines.Length > 0 && text.EndsWith('\n') && lines[^1].Length == 0)
            {
                lines = lines[..^1];
            }
            return new SourceRecord(ToRelative(repoRootPath, f), lines, text);
        }).ToList();
        var combinedSource = string.Join("\n", sourceRecords.Select(r => r.Text));

        var centralFiles = GetAncestorFiles(projectDirectory, repoRootPath, "Directory.Packages.props");
        var buildPropsFiles = GetAncestorFiles(projectDirectory, repoRootPath, "Directory.Build.props");
        var centralVersions = new Dictionary<string, PackageNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var centralFile in centralFiles.OrderBy(f => f.Length))
        {
            foreach (var node in GetPackageNodes(centralFile, "PackageVersion"))
            {
                centralVersions[node.Id] = node;
            }
        }

        var packageRefs = new List<PackageOwnershipEntry>();
        foreach (var owner in new[] { project }.Concat(buildPropsFiles))
        {
            foreach (var node in GetPackageNodes(owner, "PackageReference"))
            {
                centralVersions.TryGetValue(node.Id, out var central);
                var version = !string.IsNullOrWhiteSpace(node.Version) ? node.Version : central?.Version;
                var referenceOwner = ToRelative(repoRootPath, owner);
                string? versionOwner = null;
                string ownership;
                if (!string.IsNullOrWhiteSpace(node.Version))
                {
                    versionOwner = ToRelative(repoRootPath, owner);
                    ownership = "project-or-import";
                }
                else if (central is not null)
                {
                    versionOwner = ToRelative(repoRootPath, central.Owner);
                    ownership = "central";
                }
                else
                {
                    ownership = "unresolved-or-transitive";
                }
                packageRefs.Add(new PackageOwnershipEntry(node.Id, version, referenceOwner, versionOwner, ownership));
            }
        }

        var packages = packageRefs
            .GroupBy(p => (p.Id, p.ReferenceOwner), new TupleIgnoreCaseComparer())
            .Select(g => g.First())
            .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ReferenceOwner, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var packageIds = new HashSet<string>(packages.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

        var webUsages = new List<UsageLocation>();
        var focusedWebUsages = new List<UsageLocation>();
        var sharedWebUsages = new List<UsageLocation>();
        var focusedAppUsages = new List<UsageLocation>();
        var sharedAppUsages = new List<UsageLocation>();
        var managedWebFixtureUsages = new List<UsageLocation>();
        var blockingWebFixtureUsages = new List<UsageLocation>();
        var managedAppFixtureUsages = new List<UsageLocation>();
        var blockingAppFixtureUsages = new List<UsageLocation>();
        var hostTestOwnerships = new List<HostTestOwnership>();
        var directWebHostConstructions = new List<UsageLocation>();
        var inheritance = new List<InheritanceEntry>();

        foreach (var record in sourceRecords)
        {
            foreach (Match fieldMatch in Regex.Matches(record.Text, @"\bIHostTest\s+(?<name>_[A-Za-z_][A-Za-z0-9_]*)\s*(?:[;=])", RegexOptions.None, RegexTimeout))
            {
                var fieldName = fieldMatch.Groups["name"].Value;
                var escaped = Regex.Escape(fieldName);
                hostTestOwnerships.Add(new HostTestOwnership(
                    record.Path,
                    fieldName,
                    Regex.IsMatch(record.Text, $@"{escaped}\s*\.\s*Dispose\s*\(", RegexOptions.None, RegexTimeout),
                    Regex.IsMatch(record.Text, $@"{escaped}\s*\.\s*DisposeAsync\s*\(", RegexOptions.None, RegexTimeout),
                    Regex.IsMatch(record.Text, @"\bOnDisposeManagedResources\s*\(", RegexOptions.None, RegexTimeout),
                    Regex.IsMatch(record.Text, @"\bOnDisposeManagedResourcesAsync\s*\(", RegexOptions.None, RegexTimeout)));
            }

            for (var index = 0; index < record.Lines.Length; index++)
            {
                var line = record.Lines[index];
                var lineNumber = index + 1;
                var trimmed = line.Trim();

                if (Regex.IsMatch(line, @"\bWebApplicationFactory(?:\s*<|\b)", RegexOptions.None, RegexTimeout))
                    webUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"\bWebApplicationTestFactory\s*\.\s*Create\s*<", RegexOptions.None, RegexTimeout))
                    focusedWebUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @":\s*WebApplicationTest\s*<", RegexOptions.None, RegexTimeout))
                    sharedWebUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"\bApplicationTestFactory\s*\.\s*Create\s*<", RegexOptions.None, RegexTimeout))
                    focusedAppUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @":\s*ApplicationTest\s*<", RegexOptions.None, RegexTimeout))
                    sharedAppUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"(?<!Blocking)ManagedWebApplicationFixture\s*<", RegexOptions.None, RegexTimeout))
                    managedWebFixtureUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"\bBlockingManagedWebApplicationFixture\s*<", RegexOptions.None, RegexTimeout))
                    blockingWebFixtureUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"(?<!Blocking)ManagedApplicationFixture\s*<", RegexOptions.None, RegexTimeout))
                    managedAppFixtureUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"\bBlockingManagedApplicationFixture\s*<", RegexOptions.None, RegexTimeout))
                    blockingAppFixtureUsages.Add(new(record.Path, lineNumber, trimmed));
                if (Regex.IsMatch(line, @"\bWebApplication\s*\.\s*CreateBuilder\s*\(", RegexOptions.None, RegexTimeout)
                    || Regex.IsMatch(line, @"\bWebHost\s*\.\s*CreateDefaultBuilder\s*\(", RegexOptions.None, RegexTimeout)
                    || Regex.IsMatch(line, @"\bHost\s*\.\s*Create(?:DefaultBuilder|ApplicationBuilder)\s*\(", RegexOptions.None, RegexTimeout)
                    || Regex.IsMatch(line, @"\bnew\s+(?:WebHostBuilder|HostBuilder|TestServer)\s*\(", RegexOptions.None, RegexTimeout)
                    || Regex.IsMatch(line, @"\bUseTestServer\s*\(", RegexOptions.None, RegexTimeout))
                {
                    directWebHostConstructions.Add(new(record.Path, lineNumber, trimmed));
                }

                var classMatch = Regex.Match(line, @"\bclass\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)[^:\r\n]*:\s*(?<base>[^\{]+)", RegexOptions.None, RegexTimeout);
                if (classMatch.Success)
                {
                    inheritance.Add(new(record.Path, lineNumber, classMatch.Groups["name"].Value, classMatch.Groups["base"].Value.Trim()));
                }
            }
        }

        var projectReferences = GetProjectReferencePaths(project);
        var referencedHosts = projectReferences.Select(pr =>
        {
            var prText = File.ReadAllText(pr, Utf8NoBom);
            var prDir = Path.GetDirectoryName(pr)!;
            var prSource = string.Join("\n", GetSourceFiles(prDir).Select(f => File.ReadAllText(f, Utf8NoBom)));
            return new ReferencedHost(
                Path: ToRelative(repoRootPath, pr),
                GenericHost: TestGenericHostEntryPoint(prSource),
                WebHost: TestWebEntryPoint(prText, prSource),
                HostPattern: GetHostPattern(prSource),
                Executable: Regex.IsMatch(prText, @"<OutputType>\s*Exe\s*</OutputType>|Microsoft\.NET\.Sdk\.(?:Worker|Web)", RegexOptions.None, RegexTimeout));
        }).OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();

        var isWeb = webUsages.Count > 0
            || packageIds.Contains("Microsoft.AspNetCore.Mvc.Testing")
            || packageIds.Contains("Microsoft.AspNetCore.TestHost")
            || packageIds.Contains("Codebelt.Extensions.Xunit.Hosting.AspNetCore")
            || Regex.IsMatch(combinedSource, @"\b(WebApplicationTestFactory|WebApplicationTest<|TestServer)\b", RegexOptions.None, TimeSpan.FromSeconds(2))
            || referencedHosts.Any(h => h.WebHost);

        var isApplication = !isWeb && (
            Regex.IsMatch(combinedSource, @"\b(ApplicationTestFactory|ApplicationTest<|ManagedApplicationFixture|BlockingManagedApplicationFixture)\b", RegexOptions.None, TimeSpan.FromSeconds(2))
            || referencedHosts.Any(h => h.GenericHost)
            || referencedHosts.Any(h => h.Executable)
            || Regex.IsMatch(combinedSource, @"\b(IHostedService|BackgroundService)\b", RegexOptions.None, TimeSpan.FromSeconds(2)));

        string role;
        if (isWeb) role = "ASP.NET Core functional test";
        else if (isApplication) role = "Console or worker functional test";
        else role = "Ordinary unit test";

        string xunitGeneration;
        if (packageIds.Contains("xunit.v3") || Regex.IsMatch(combinedSource, @"\bXunit\.v3\b", RegexOptions.None, TimeSpan.FromSeconds(2)))
        {
            xunitGeneration = "v3";
        }
        else if (packageIds.Contains("xunit") || packageIds.Contains("xunit.core") || Regex.IsMatch(combinedSource, @"\bXunit\.Abstractions\b", RegexOptions.None, TimeSpan.FromSeconds(2)))
        {
            xunitGeneration = "v2";
        }
        else
        {
            xunitGeneration = "unknown";
        }

        string[] frameworks;
        if (!string.IsNullOrWhiteSpace(properties.TargetFrameworks))
        {
            frameworks = properties.TargetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries);
        }
        else if (!string.IsNullOrWhiteSpace(properties.TargetFramework))
        {
            frameworks = [properties.TargetFramework];
        }
        else
        {
            frameworks = Array.Empty<string>();
        }

        var blockers = new List<string>();
        if (role == "Console or worker functional test" && referencedHosts.Count > 0 && !referencedHosts.Any(h => h.GenericHost))
        {
            blockers.Add("The referenced executable does not expose a detectable Generic Host entry point. Test-only scope must report the required application-host adaptation; application scope must adapt bootstrap before using ApplicationTestFactory.");
        }
        if (role == "Console or worker functional test" && projectReferences.Count == 0 && !Regex.IsMatch(combinedSource, @"\b(ApplicationTestFactory|ApplicationTest<)\b", RegexOptions.None, TimeSpan.FromSeconds(2)))
        {
            blockers.Add("No referenced executable or existing Codebelt application-test entry point was found for the console/worker functional-test role.");
        }
        if (!string.IsNullOrWhiteSpace(expectedWebPattern))
        {
            if (role != "ASP.NET Core functional test")
                blockers.Add($"The requested {expectedWebPattern} web postcondition cannot be applied because the selected project was classified as '{role}'.");
            if (webUsages.Count > 0)
                blockers.Add("The selected web migration still contains WebApplicationFactory. Removing every selected legacy factory is required.");
            if (directWebHostConstructions.Count > 0)
                blockers.Add("The selected web migration constructs a replacement host in test code. Bootstrap the production entry point through the selected Codebelt web-test abstraction instead of replaying Program, WebApplication.CreateBuilder, or TestServer setup.");
            if (blockingWebFixtureUsages.Count > 0)
                blockers.Add("The selected web migration still uses deprecated BlockingManagedWebApplicationFixture. Replace it with entrypoint-owned ManagedWebApplicationFixture; the blocking type is scheduled for removal.");
            if (managedWebFixtureUsages.Count == 0)
                blockers.Add("The selected web migration must explicitly use ManagedWebApplicationFixture<TEntryPoint> so the application entry point owns startup.");
            foreach (var ownership in hostTestOwnerships)
            {
                if (!ownership.SynchronousDispose || !ownership.AsynchronousDispose || !ownership.SynchronousHook || !ownership.AsynchronousHook)
                    blockers.Add($"The focused harness '{ownership.Path}' owns {ownership.Field} but does not dispose it through both synchronous and asynchronous Test disposal hooks.");
            }
            if (expectedWebPattern == "Focused" && focusedWebUsages.Count == 0)
                blockers.Add("The focused web postcondition requires at least one WebApplicationTestFactory.Create<TEntryPoint> call in the selected project.");
            if (expectedWebPattern == "Shared" && sharedWebUsages.Count == 0)
                blockers.Add("The shared web postcondition requires a test class derived from WebApplicationTest<TEntryPoint, TFixture> in the selected project.");
        }
        if (!string.IsNullOrWhiteSpace(expectedApplicationPattern))
        {
            if (role != "Console or worker functional test")
                blockers.Add($"The requested {expectedApplicationPattern} application postcondition cannot be applied because the selected project was classified as '{role}'.");
            if (directWebHostConstructions.Count > 0)
                blockers.Add("The selected application migration constructs a replacement host in test code. Bootstrap the production entry point through the selected Codebelt application-test abstraction instead of replaying Program or Generic Host setup.");
            if (blockingAppFixtureUsages.Count > 0)
                blockers.Add("The selected application migration still uses deprecated BlockingManagedApplicationFixture. Replace it with entrypoint-owned ManagedApplicationFixture; the blocking type is scheduled for removal.");
            if (managedAppFixtureUsages.Count == 0)
                blockers.Add("The selected application migration must explicitly use ManagedApplicationFixture<TEntryPoint> so the application entry point owns startup.");
            foreach (var ownership in hostTestOwnerships)
            {
                if (!ownership.SynchronousDispose || !ownership.AsynchronousDispose || !ownership.SynchronousHook || !ownership.AsynchronousHook)
                    blockers.Add($"The focused harness '{ownership.Path}' owns {ownership.Field} but does not dispose it through both synchronous and asynchronous Test disposal hooks.");
            }
            if (expectedApplicationPattern == "Focused" && focusedAppUsages.Count == 0)
                blockers.Add("The focused application postcondition requires at least one ApplicationTestFactory.Create<TEntryPoint> call in the selected project.");
            if (expectedApplicationPattern == "Shared" && sharedAppUsages.Count == 0)
                blockers.Add("The shared application postcondition requires a test class derived from ApplicationTest<TEntryPoint, TFixture> in the selected project.");
        }

        var recommendations = new List<string>();
        foreach (var package in packages)
        {
            if (!Regex.IsMatch(package.Id, @"^Codebelt\.Extensions\.Xunit(\.App|\.Hosting(\.AspNetCore)?)?$", RegexOptions.IgnoreCase, RegexTimeout)) continue;
            var normalized = (package.Version ?? string.Empty).Split('-', 2)[0];
            if (!Version.TryParse(normalized, out var parsedVersion)) continue;
            if (parsedVersion < ManagedFixtureFloor)
            {
                recommendations.Add($"Raise {package.Id} from {package.Version} to at least {ManagedFixtureFloor} in {package.VersionOwner}; ManagedWebApplicationFixture and ManagedApplicationFixture do not exist below that version, so the required pattern cannot compile until the version is raised.");
            }
        }
        if (xunitGeneration == "v2")
            recommendations.Add("Modernize the selected project to xUnit v3 and Microsoft Testing Platform while preserving target frameworks and package ownership.");
        if (!string.Equals(properties.UseMicrosoftTestingPlatformRunner, "true", StringComparison.OrdinalIgnoreCase))
            recommendations.Add("Enable UseMicrosoftTestingPlatformRunner for the selected xUnit v3 test project, preferably in its existing shared test-project property owner.");
        if (webUsages.Count > 0)
            recommendations.Add("Replace every selected WebApplicationFactory usage and preserve configuration, start behavior, clients, services, disposal, and isolation.");
        if (blockingWebFixtureUsages.Count > 0)
            recommendations.Add("Replace deprecated BlockingManagedWebApplicationFixture usage with entrypoint-owned ManagedWebApplicationFixture; the blocking type is scheduled for removal.");
        if (blockingAppFixtureUsages.Count > 0)
            recommendations.Add("Replace deprecated BlockingManagedApplicationFixture usage with entrypoint-owned ManagedApplicationFixture; the blocking type is scheduled for removal.");
        recommendations.Add(role switch
        {
            "Ordinary unit test" => "Use Test or an established Test-derived base with ITestOutputHelper.",
            "ASP.NET Core functional test" => "Use WebApplicationTestFactory with an explicit ManagedWebApplicationFixture for focused ownership or WebApplicationTest with ManagedWebApplicationFixture for shared fixture ownership.",
            _ => "Use ApplicationTestFactory with an explicit ManagedApplicationFixture for focused ownership or ApplicationTest with ManagedApplicationFixture for shared fixture ownership.",
        });

        return new JsonObject
        {
            ["project"] = ToRelative(repoRootPath, project),
            ["role"] = role,
            ["frameworks"] = ToStringArray(frameworks),
            ["xunitGeneration"] = xunitGeneration,
            ["properties"] = new JsonObject
            {
                ["isTestProject"] = properties.IsTestProject,
                ["outputType"] = properties.OutputType,
                ["useMicrosoftTestingPlatformRunner"] = properties.UseMicrosoftTestingPlatformRunner,
                ["managePackageVersionsCentrally"] = properties.ManagePackageVersionsCentrally,
                ["rootNamespace"] = properties.RootNamespace,
            },
            ["packageOwnership"] = ToPackageArray(packages),
            ["inheritance"] = ToInheritanceArray(inheritance),
            ["webApplicationFactoryUsages"] = ToUsageArray(webUsages),
            ["focusedWebApplicationTestFactoryUsages"] = ToUsageArray(focusedWebUsages),
            ["sharedWebApplicationTestUsages"] = ToUsageArray(sharedWebUsages),
            ["focusedApplicationTestFactoryUsages"] = ToUsageArray(focusedAppUsages),
            ["sharedApplicationTestUsages"] = ToUsageArray(sharedAppUsages),
            ["managedWebApplicationFixtureUsages"] = ToUsageArray(managedWebFixtureUsages),
            ["blockingManagedWebApplicationFixtureUsages"] = ToUsageArray(blockingWebFixtureUsages),
            ["managedApplicationFixtureUsages"] = ToUsageArray(managedAppFixtureUsages),
            ["blockingManagedApplicationFixtureUsages"] = ToUsageArray(blockingAppFixtureUsages),
            ["hostTestOwnerships"] = ToHostTestOwnershipArray(hostTestOwnerships),
            ["directWebHostConstructions"] = ToUsageArray(directWebHostConstructions),
            ["referencedApplications"] = ToReferencedHostArray(referencedHosts),
            ["recommendations"] = ToStringArray(recommendations),
            ["blockers"] = ToStringArray(blockers),
        };
    }

    private static async Task<EvaluatedProperties> GetEvaluatedPropertiesAsync(string projectPath, TimeSpan timeout, CancellationToken token)
    {
        var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        string[] args =
        [
            "msbuild", projectPath, "-nologo", "-nodeReuse:false",
            "-getProperty:TargetFramework,TargetFrameworks,IsTestProject,OutputType,ManagePackageVersionsCentrally,UseMicrosoftTestingPlatformRunner,RootNamespace",
        ];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(timeout);
        var startInfo = Git.CreateStartInfo(dotnet, Path.GetDirectoryName(projectPath)!, args);
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        Git.Result result;
        try
        {
            result = await Git.RunProcessAsync(startInfo, linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"dotnet msbuild property evaluation timed out after {timeout.TotalSeconds:0.#}s for '{projectPath}'.");
        }

        if (result.Code != 0)
        {
            throw new InvalidOperationException($"dotnet msbuild property evaluation failed for '{projectPath}' with exit code {result.Code}.\n{result.Output}\n{result.Error}");
        }

        try
        {
            var jsonStart = result.Output.IndexOf('{');
            if (jsonStart < 0) throw new JsonException("No JSON object in msbuild output.");
            using var doc = JsonDocument.Parse(result.Output[jsonStart..]);
            var props = doc.RootElement.GetProperty("Properties");
            string Prop(string name) => props.TryGetProperty(name, out var val) ? val.GetString() ?? string.Empty : string.Empty;
            return new EvaluatedProperties(
                Prop("TargetFramework"),
                Prop("TargetFrameworks"),
                Prop("IsTestProject"),
                Prop("OutputType"),
                Prop("ManagePackageVersionsCentrally"),
                Prop("UseMicrosoftTestingPlatformRunner"),
                Prop("RootNamespace"));
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"dotnet msbuild did not return parseable JSON for '{projectPath}'.\n{result.Output}\n{result.Error}", exception);
        }
    }

    private static string ResolveContainedPath(string root, string path)
    {
        var resolvedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.IsPathRooted(path) ? path : Path.Combine(resolvedRoot, path);
        var resolvedCandidate = Path.GetFullPath(candidate);
        if (!File.Exists(resolvedCandidate) && !Directory.Exists(resolvedCandidate))
            throw new FileNotFoundException($"Path not found: {path}", resolvedCandidate);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!resolvedCandidate.StartsWith(resolvedRoot + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(resolvedCandidate, resolvedRoot, comparison))
        {
            throw new InvalidOperationException($"Path '{path}' is outside repository root '{resolvedRoot}'.");
        }
        return resolvedCandidate;
    }

    private static string ToRelative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static List<string> GetAncestorFiles(string startDirectory, string root, string name)
    {
        var files = new List<string>();
        var current = new DirectoryInfo(startDirectory);
        var rootPath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, name);
            if (File.Exists(candidate)) files.Add(Path.GetFullPath(candidate));
            if (string.Equals(current.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), rootPath, comparison)) break;
            current = current.Parent;
        }
        return files;
    }

    private static List<PackageNode> GetPackageNodes(string path, string nodeName)
    {
        try
        {
            var doc = XDocument.Parse(File.ReadAllText(path, Utf8NoBom));
            var list = new List<PackageNode>();
            foreach (var elem in doc.Descendants().Where(e => e.Name.LocalName == nodeName))
            {
                var id = elem.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var versionElem = elem.Elements().FirstOrDefault(e => e.Name.LocalName == "Version");
                var versionAttr = elem.Attribute("Version")?.Value;
                string? version;
                if (versionElem is not null) version = versionElem.Value;
                else version = !string.IsNullOrWhiteSpace(versionAttr) ? versionAttr : null;
                list.Add(new PackageNode(id, version, path));
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static List<string> GetProjectReferencePaths(string path)
    {
        try
        {
            var doc = XDocument.Parse(File.ReadAllText(path, Utf8NoBom));
            var dir = Path.GetDirectoryName(path)!;
            var results = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var elem in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = elem.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include)) continue;
                var candidate = Path.GetFullPath(Path.Combine(dir, include.Replace('\\', Path.DirectorySeparatorChar)));
                if (File.Exists(candidate)) results.Add(candidate);
            }
            return [.. results];
        }
        catch
        {
            return [];
        }
    }

    private static List<string> GetSourceFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj)[\\/]"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool TestGenericHostEntryPoint(string source) =>
        Regex.IsMatch(source, @"Host\.Create(DefaultBuilder|ApplicationBuilder)|HostApplicationBuilder|WebApplication\.CreateBuilder|CreateHostBuilder\s*\(|:\s*(ConsoleProgram|MinimalConsoleProgram|WorkerProgram|MinimalWorkerProgram|WebProgram|MinimalWebProgram)", RegexOptions.None, TimeSpan.FromSeconds(2));

    private static bool TestWebEntryPoint(string projectText, string source) =>
        Regex.IsMatch(projectText, @"Microsoft\.NET\.Sdk\.Web", RegexOptions.None, TimeSpan.FromSeconds(2))
        || Regex.IsMatch(source, @"WebApplication\.CreateBuilder|:\s*(WebProgram|MinimalWebProgram)", RegexOptions.None, TimeSpan.FromSeconds(2));

    private static string? GetHostPattern(string source)
    {
        foreach (var pattern in new[] { "MinimalConsoleProgram", "MinimalWorkerProgram", "MinimalWebProgram", "ConsoleProgram", "WorkerProgram", "WebProgram" })
        {
            if (Regex.IsMatch(source, $@":\s*{pattern}(?:\s*<|\b)", RegexOptions.None, TimeSpan.FromSeconds(2))) return pattern;
        }
        if (Regex.IsMatch(source, @"WebApplication\.CreateBuilder", RegexOptions.None, TimeSpan.FromSeconds(2))) return "ASP.NET Core minimal host";
        if (Regex.IsMatch(source, @"Host\.Create(DefaultBuilder|ApplicationBuilder)|HostApplicationBuilder|CreateHostBuilder\s*\(", RegexOptions.None, TimeSpan.FromSeconds(2))) return "Generic Host";
        return null;
    }

    private static JsonArray ToStringArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var i in items) arr.Add(i);
        return arr;
    }

    private static JsonArray ToUsageArray(List<UsageLocation> items)
    {
        var arr = new JsonArray();
        foreach (var item in items.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Line))
        {
            arr.Add(new JsonObject { ["path"] = item.Path, ["line"] = item.Line, ["text"] = item.Text });
        }
        return arr;
    }

    private static JsonArray ToInheritanceArray(List<InheritanceEntry> items)
    {
        var arr = new JsonArray();
        foreach (var item in items.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Line))
        {
            arr.Add(new JsonObject { ["path"] = item.Path, ["line"] = item.Line, ["type"] = item.Type, ["baseTypes"] = item.BaseTypes });
        }
        return arr;
    }

    private static JsonArray ToPackageArray(List<PackageOwnershipEntry> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["version"] = item.Version,
                ["referenceOwner"] = item.ReferenceOwner,
                ["versionOwner"] = item.VersionOwner,
                ["ownership"] = item.Ownership,
            });
        }
        return arr;
    }

    private static JsonArray ToHostTestOwnershipArray(List<HostTestOwnership> items)
    {
        var arr = new JsonArray();
        foreach (var item in items.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Field, StringComparer.OrdinalIgnoreCase))
        {
            arr.Add(new JsonObject
            {
                ["path"] = item.Path,
                ["field"] = item.Field,
                ["synchronousDispose"] = item.SynchronousDispose,
                ["asynchronousDispose"] = item.AsynchronousDispose,
                ["synchronousHook"] = item.SynchronousHook,
                ["asynchronousHook"] = item.AsynchronousHook,
            });
        }
        return arr;
    }

    private static JsonArray ToReferencedHostArray(List<ReferencedHost> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(new JsonObject
            {
                ["path"] = item.Path,
                ["genericHost"] = item.GenericHost,
                ["webHost"] = item.WebHost,
                ["hostPattern"] = item.HostPattern,
                ["executable"] = item.Executable,
            });
        }
        return arr;
    }

    internal sealed record InspectionOutput(JsonObject Report, bool PostconditionFailed);
    private sealed record EvaluatedProperties(string TargetFramework, string TargetFrameworks, string IsTestProject, string OutputType, string ManagePackageVersionsCentrally, string UseMicrosoftTestingPlatformRunner, string RootNamespace);
    private sealed record SourceRecord(string Path, string[] Lines, string Text);
    private sealed record PackageNode(string Id, string? Version, string Owner);
    private sealed record PackageOwnershipEntry(string Id, string? Version, string ReferenceOwner, string? VersionOwner, string Ownership);
    private sealed record UsageLocation(string Path, int Line, string Text);
    private sealed record InheritanceEntry(string Path, int Line, string Type, string BaseTypes);
    private sealed record HostTestOwnership(string Path, string Field, bool SynchronousDispose, bool AsynchronousDispose, bool SynchronousHook, bool AsynchronousHook);
    private sealed record ReferencedHost(string Path, bool GenericHost, bool WebHost, string? HostPattern, bool Executable);
    private sealed class TupleIgnoreCaseComparer : IEqualityComparer<(string Id, string Owner)>
    {
        public bool Equals((string Id, string Owner) x, (string Id, string Owner) y) =>
            string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Owner, y.Owner, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Id, string Owner) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Owner));
    }
}
