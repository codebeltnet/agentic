using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed class RunActionProjectMeta
{
    public required string FullPath { get; init; }
    public required string RelPath { get; init; }
    public required string AssemblyName { get; init; }
    public required string PackageId { get; init; }
    public bool IsPackable { get; set; } = true;
    public bool IsTest { get; init; }
    public string? Version { get; set; }
    public string Sdk { get; set; } = "Microsoft.NET.Sdk";
    public List<string> TargetFrameworks { get; } = new();
    public List<(string Id, string? Version)> PackageReferences { get; } = new();
    public List<string> ProjectReferences { get; } = new();
    public List<string> FrameworkReferences { get; } = new();
    public Dictionary<string, string> CentralPackageVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record MsBuildProcessResult(int ExitCode, string StdOut);

internal sealed record EvaluatedProjectMetadata(
    string FullPath,
    bool IsPackable,
    bool IsTestProject,
    string? PackageId,
    string? AssemblyName,
    string? Version,
    string? OutputType,
    string Sdk,
    List<string> TargetFrameworks,
    List<string> ProjectReferences,
    List<(string Id, string? Version)> PackageReferences,
    List<string> FrameworkReferences,
    Dictionary<string, string> CentralPackageVersions);

// Reads Directory.Build.props and Directory.Packages.props as plain XML, with per-directory caches, for
// projects MSBuild could not evaluate and for the repository-root central package versions.
internal sealed class StaticProjectPropsReader(string root)
{
    private readonly Dictionary<string, (string? Version, bool? IsPackable)> dirBuildPropsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> dirPackageVersionsCache = new(StringComparer.OrdinalIgnoreCase);

    public (string? Version, bool? IsPackable) ReadDirectoryBuildProps(string dir)
    {
        if (dirBuildPropsCache.TryGetValue(dir, out var cached)) { return cached; }
        string? version = null;
        bool? isPackable = null;
        var buildProps = Path.Combine(dir, "Directory.Build.props");
        if (File.Exists(buildProps))
        {
            try
            {
                var xdoc = XDocument.Load(buildProps);
                foreach (var el in xdoc.Descendants())
                {
                    if (IsInsideConditionalElement(el)) { continue; }
                    if (el.Name.LocalName is "Version" or "PackageVersion" or "VersionPrefix" &&
                        !string.IsNullOrWhiteSpace(el.Value) && !el.Value.Contains("$("))
                    {
                        version = el.Value.Trim();
                    }
                    else if (el.Name.LocalName == "IsPackable" && bool.TryParse(el.Value.Trim(), out var b))
                    {
                        isPackable = b;
                    }
                }
            }
            catch
            {
                // Ignore unreadable Directory.Build.props XML.
            }
        }
        var parsed = (version, isPackable);
        dirBuildPropsCache[dir] = parsed;
        return parsed;
    }

    public Dictionary<string, string> ReadDirectoryPackagesProps(string dir)
    {
        if (dirPackageVersionsCache.TryGetValue(dir, out var cached)) { return cached; }
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pkgProps = Path.Combine(dir, "Directory.Packages.props");
        if (File.Exists(pkgProps))
        {
            try
            {
                var xdoc = XDocument.Load(pkgProps);
                foreach (var el in xdoc.Descendants().Where(e => e.Name.LocalName == "PackageVersion"))
                {
                    var id = el.Attribute("Include")?.Value?.Trim();
                    var ver = el.Attribute("Version")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(ver))
                    {
                        versions[id] = ver;
                    }
                }
            }
            catch
            {
                // Ignore unreadable Directory.Packages.props XML.
            }
        }
        dirPackageVersionsCache[dir] = versions;
        return versions;
    }

    public List<string> GetAncestorChain(string startDir)
    {
        var chain = new List<string>();
        for (var dir = startDir;
            dir is not null && (PathsEqual(dir, root) || IsPathUnderDirectory(dir, root));
            dir = Path.GetDirectoryName(dir))
        {
            chain.Add(dir);
        }
        chain.Reverse();
        return chain;
    }
}

internal static class DocfxMsBuildProjectEvaluator
{
    public static bool HasExplicitProjectVersionDeclaration(string projectPath, string repoRoot, bool usesDynamicVersioning)
    {
        if (usesDynamicVersioning)
        {
            // When MinVer/NBGV is referenced, only accept 1.0.0 if the .csproj itself declares it unconditionally.
            return FileDeclaresExplicitVersion(projectPath);
        }

        if (FileDeclaresExplicitVersion(projectPath))
        {
            return true;
        }

        var projDir = Path.GetDirectoryName(projectPath);
        for (var dir = projDir;
             dir is not null && (PathsEqual(dir, repoRoot) || IsPathUnderDirectory(dir, repoRoot));
             dir = Path.GetDirectoryName(dir))
        {
            if (FileDeclaresExplicitVersion(Path.Combine(dir, "Directory.Build.props")) ||
                FileDeclaresExplicitVersion(Path.Combine(dir, "Directory.Build.targets")))
            {
                return true;
            }
        }

        return false;
    }

    public static bool FileDeclaresExplicitVersion(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var xdoc = XDocument.Load(filePath);
            foreach (var el in xdoc.Descendants())
            {
                if (el.Name.LocalName is "Version" or "PackageVersion" or "VersionPrefix" &&
                    !string.IsNullOrWhiteSpace(el.Value))
                {
                    var val = el.Value.Trim();
                    if (val.Equals("1.0.0", StringComparison.OrdinalIgnoreCase) || val.Contains("$(", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable XML.
        }

        return false;
    }

    public static bool HasExplicitPackableTrue(string projectPath, string repoRoot)
    {
        static bool CheckFile(string path, bool requireUnconditional)
        {
            if (!File.Exists(path)) { return false; }
            try
            {
                var xdoc = XDocument.Load(path);
                return xdoc.Descendants().Any(el =>
                    el.Name.LocalName == "IsPackable" &&
                    (!requireUnconditional || !IsInsideConditionalElement(el)) &&
                    string.Equals(el.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        if (CheckFile(projectPath, requireUnconditional: false)) { return true; }
        var projDir = Path.GetDirectoryName(projectPath);
        for (var dir = projDir;
             dir is not null && (PathsEqual(dir, repoRoot) || IsPathUnderDirectory(dir, repoRoot));
             dir = Path.GetDirectoryName(dir))
        {
            if (CheckFile(Path.Combine(dir, "Directory.Build.props"), requireUnconditional: true) ||
                CheckFile(Path.Combine(dir, "Directory.Build.targets"), requireUnconditional: true))
            {
                return true;
            }
        }

        return false;
    }

    // runDotnet(arguments, workingDirectory) runs `dotnet <arguments>`; the caller owns process permissions.
    public static Dictionary<string, EvaluatedProjectMetadata> EvaluateProjectsWithMsBuild(
        string repoRoot,
        IReadOnlyList<string> projectPaths,
        string? preferredFramework,
        Func<string, string, MsBuildProcessResult> runDotnet)
    {
        var result = new Dictionary<string, EvaluatedProjectMetadata>(StringComparer.OrdinalIgnoreCase);
        var existingProjects = projectPaths
            .Select(Path.GetFullPath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (existingProjects.Count == 0)
        {
            return result;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-msbuild-eval-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var collectorPath = Path.Combine(tempDir, "collector.targets");
            const string collectorTargetsXml = """
                <Project>
                  <Target Name="_DocfxCollectInnerMeta" Returns="@(_DocfxInnerItem)">
                    <PropertyGroup>
                      <_DocfxFrameworkRefs>@(FrameworkReference->'%(Identity)|%(IsImplicitlyDefined)', ';')</_DocfxFrameworkRefs>
                      <_DocfxProjectRefs>@(ProjectReference->'%(FullPath)', ';')</_DocfxProjectRefs>
                      <_DocfxPackageRefs>@(PackageReference->'%(Identity)=%(Version)', ';')</_DocfxPackageRefs>
                      <_DocfxCentralVersions>@(PackageVersion->'%(Identity)=%(Version)', ';')</_DocfxCentralVersions>
                    </PropertyGroup>
                    <ItemGroup>
                      <_DocfxInnerItem Include="$(MSBuildProjectFullPath)">
                        <FrameworkRefs>$(_DocfxFrameworkRefs)</FrameworkRefs>
                        <ProjectRefs>$(_DocfxProjectRefs)</ProjectRefs>
                        <PackageRefs>$(_DocfxPackageRefs)</PackageRefs>
                        <CentralVersions>$(_DocfxCentralVersions)</CentralVersions>
                        <UsingMicrosoftNETSdkWeb>$(UsingMicrosoftNETSdkWeb)</UsingMicrosoftNETSdkWeb>
                      </_DocfxInnerItem>
                    </ItemGroup>
                  </Target>
                  <Target Name="_DocfxCollectProjectMeta" Returns="@(_DocfxMetaItem)">
                    <PropertyGroup>
                      <_DocfxTargetTfm Condition="'$(TargetFramework)' == '' and '$(TargetFrameworks)' != ''">$(TargetFrameworks.Split(';')[0])</_DocfxTargetTfm>
                      <_DocfxTargetTfm Condition="'$(TargetFramework)' == '' and '$(TargetFrameworks)' != '' and $([System.String]::Copy('$(_DocfxTargetTfm)').StartsWith('netstandard')) and $([System.Text.RegularExpressions.Regex]::IsMatch('$(TargetFrameworks)', '(?:^|;)net\d+\.\d+(?:$|;)'))">$([System.Text.RegularExpressions.Regex]::Match('$(TargetFrameworks)', '(?:^|;)(net\d+\.\d+)(?:$|;)').Groups[1].Value)</_DocfxTargetTfm>
                      <_DocfxTargetTfm Condition="'$(_DocfxPreferredTfm)' != '' and '$(TargetFramework)' == '' and $([System.String]::Copy(';$(TargetFrameworks);').Contains(';$(_DocfxPreferredTfm);'))">$(_DocfxPreferredTfm)</_DocfxTargetTfm>
                      <_DocfxFrameworkRefs>@(FrameworkReference->'%(Identity)|%(IsImplicitlyDefined)', ';')</_DocfxFrameworkRefs>
                      <_DocfxProjectRefs>@(ProjectReference->'%(FullPath)', ';')</_DocfxProjectRefs>
                      <_DocfxPackageRefs>@(PackageReference->'%(Identity)=%(Version)', ';')</_DocfxPackageRefs>
                      <_DocfxCentralVersions>@(PackageVersion->'%(Identity)=%(Version)', ';')</_DocfxCentralVersions>
                      <_DocfxInnerWebSdk>$(UsingMicrosoftNETSdkWeb)</_DocfxInnerWebSdk>
                    </PropertyGroup>
                    <MSBuild Condition="'$(_DocfxTargetTfm)' != ''"
                             Projects="$(MSBuildProjectFullPath)"
                             Targets="_DocfxCollectInnerMeta"
                             Properties="TargetFramework=$(_DocfxTargetTfm)">
                      <Output TaskParameter="TargetOutputs" ItemName="_DocfxInnerResult" />
                    </MSBuild>
                    <PropertyGroup Condition="'@(_DocfxInnerResult)' != ''">
                      <_DocfxFrameworkRefs>$(_DocfxFrameworkRefs);@(_DocfxInnerResult->'%(FrameworkRefs)', ';')</_DocfxFrameworkRefs>
                      <_DocfxProjectRefs>$(_DocfxProjectRefs);@(_DocfxInnerResult->'%(ProjectRefs)', ';')</_DocfxProjectRefs>
                      <_DocfxPackageRefs>$(_DocfxPackageRefs);@(_DocfxInnerResult->'%(PackageRefs)', ';')</_DocfxPackageRefs>
                      <_DocfxCentralVersions>$(_DocfxCentralVersions);@(_DocfxInnerResult->'%(CentralVersions)', ';')</_DocfxCentralVersions>
                      <_DocfxInnerWebSdk Condition="'$(_DocfxInnerWebSdk)' == ''">@(_DocfxInnerResult->'%(UsingMicrosoftNETSdkWeb)', ';')</_DocfxInnerWebSdk>
                    </PropertyGroup>
                    <ItemGroup>
                      <_DocfxMetaItem Include="$(MSBuildProjectFullPath)">
                        <IsPackable>$(IsPackable)</IsPackable>
                        <IsTestProject>$(IsTestProject)</IsTestProject>
                        <PackAsTool>$(PackAsTool)</PackAsTool>
                        <PackageId>$(PackageId)</PackageId>
                        <AssemblyName>$(AssemblyName)</AssemblyName>
                        <Version>$(Version)</Version>
                        <PackageVersion>$(PackageVersion)</PackageVersion>
                        <VersionSuffix>$(VersionSuffix)</VersionSuffix>
                        <OutputType>$(OutputType)</OutputType>
                        <TargetFramework>$(TargetFramework)</TargetFramework>
                        <TargetFrameworks>$(TargetFrameworks)</TargetFrameworks>
                        <UsingMicrosoftNETSdkWeb>$(_DocfxInnerWebSdk)</UsingMicrosoftNETSdkWeb>
                        <ProjectRefs>$(_DocfxProjectRefs)</ProjectRefs>
                        <PackageRefs>$(_DocfxPackageRefs)</PackageRefs>
                        <FrameworkRefs>$(_DocfxFrameworkRefs)</FrameworkRefs>
                        <CentralVersions>$(_DocfxCentralVersions)</CentralVersions>
                      </_DocfxMetaItem>
                    </ItemGroup>
                  </Target>
                </Project>
                """;
            File.WriteAllText(collectorPath, collectorTargetsXml, new UTF8Encoding(false));

            var traversalPath = Path.Combine(tempDir, "traversal.proj");
            var escapedCollector = System.Security.SecurityElement.Escape(collectorPath);
            var preferredProp = string.IsNullOrWhiteSpace(preferredFramework)
                ? string.Empty
                : $";_DocfxPreferredTfm={System.Security.SecurityElement.Escape(preferredFramework.Trim())}";
            var sb = new StringBuilder();
            sb.AppendLine("<Project>");
            sb.AppendLine("  <ItemGroup>");
            foreach (var p in existingProjects)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <DocfxInspectProject Include=\"{System.Security.SecurityElement.Escape(p)}\" />");
            }
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine("  <Target Name=\"CollectAll\">");
            sb.AppendLine("    <MSBuild Projects=\"@(DocfxInspectProject)\"");
            sb.AppendLine("             Targets=\"_DocfxCollectProjectMeta\"");
            sb.AppendLine("             BuildInParallel=\"true\"");
            sb.AppendLine("             StopOnFirstFailure=\"false\"");
            sb.AppendLine("             ContinueOnError=\"WarnAndContinue\"");
            sb.AppendLine(CultureInfo.InvariantCulture, $"             Properties=\"CustomAfterMicrosoftCommonTargets={escapedCollector};CustomAfterMicrosoftCommonCrossTargetingTargets={escapedCollector}{preferredProp}\">");
            sb.AppendLine("      <Output TaskParameter=\"TargetOutputs\" ItemName=\"CollectedMeta\" />");
            sb.AppendLine("    </MSBuild>");
            sb.AppendLine("  </Target>");
            sb.AppendLine("  <Target Name=\"CollectPerProject\">");
            sb.AppendLine("    <MSBuild Projects=\"%(DocfxInspectProject.Identity)\"");
            sb.AppendLine("             Targets=\"_DocfxCollectProjectMeta\"");
            sb.AppendLine("             ContinueOnError=\"WarnAndContinue\"");
            sb.AppendLine(CultureInfo.InvariantCulture, $"             Properties=\"CustomAfterMicrosoftCommonTargets={escapedCollector};CustomAfterMicrosoftCommonCrossTargetingTargets={escapedCollector}{preferredProp}\">");
            sb.AppendLine("      <Output TaskParameter=\"TargetOutputs\" ItemName=\"CollectedMeta\" />");
            sb.AppendLine("    </MSBuild>");
            sb.AppendLine("  </Target>");
            sb.AppendLine("</Project>");
            File.WriteAllText(traversalPath, sb.ToString(), new UTF8Encoding(false));

            var proc = runDotnet(
                $"msbuild \"{traversalPath}\" -nologo -m -nodeReuse:false -t:CollectAll -getItem:CollectedMeta",
                repoRoot);
            var stdout = proc.StdOut;
            if ((proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) && existingProjects.Count > 1)
            {
                // When a single unloadable project fails the parallel batch, MSBuild drops batch outputs;
                // retry per-project inside one invocation so every valid project still gets evaluated.
                var retryProc = runDotnet(
                    $"msbuild \"{traversalPath}\" -nologo -nodeReuse:false -t:CollectPerProject -getItem:CollectedMeta",
                    repoRoot);
                if (!string.IsNullOrWhiteSpace(retryProc.StdOut))
                {
                    stdout = retryProc.StdOut;
                }
            }
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return result;
            }

            var jsonStart = stdout.IndexOf('{');
            if (jsonStart < 0)
            {
                return result;
            }

            using var doc = JsonDocument.Parse(stdout[jsonStart..]);
            if (!doc.RootElement.TryGetProperty("Items", out var itemsEl) ||
                !itemsEl.TryGetProperty("CollectedMeta", out var metaArr) ||
                metaArr.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in metaArr.EnumerateArray())
            {
                var identity = ReadJsonString(item, "Identity");
                if (string.IsNullOrWhiteSpace(identity)) { continue; }
                var fullPath = Path.GetFullPath(identity);

                var isTest = string.Equals(ReadJsonString(item, "IsTestProject")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                var outputType = ReadJsonString(item, "OutputType")?.Trim();
                var packAsTool = string.Equals(ReadJsonString(item, "PackAsTool")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                var rawPackable = ReadJsonString(item, "IsPackable")?.Trim();
                bool isPackable;
                if (bool.TryParse(rawPackable, out var parsedPackable))
                {
                    isPackable = parsedPackable;
                }
                else
                {
                    isPackable = !isTest;
                }

                if (isTest ||
                    (isPackable &&
                     (string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase)) &&
                     !packAsTool &&
                     !HasExplicitPackableTrue(fullPath, repoRoot)))
                {
                    isPackable = false;
                }

                var centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var rawCentral = ReadJsonString(item, "CentralVersions") ?? string.Empty;
                foreach (var entry in rawCentral.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = entry.IndexOf('=');
                    if (eq <= 0) { continue; }
                    var id = entry[..eq].Trim();
                    var ver = entry[(eq + 1)..].Trim();
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(ver))
                    {
                        centralVersions[id] = ver;
                    }
                }

                var packageRefs = new List<(string Id, string? Version)>();
                var seenPkgRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var usesDynamicVersioning = false;
                var rawPkgRefs = ReadJsonString(item, "PackageRefs") ?? string.Empty;
                foreach (var entry in rawPkgRefs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = entry.IndexOf('=');
                    var id = (eq >= 0 ? entry[..eq] : entry).Trim();
                    var ver = (eq >= 0 ? entry[(eq + 1)..] : string.Empty).Trim();
                    if (string.IsNullOrEmpty(id)) { continue; }
                    if (id.Equals("MinVer", StringComparison.OrdinalIgnoreCase) ||
                        id.Equals("Nerdbank.GitVersioning", StringComparison.OrdinalIgnoreCase))
                    {
                        usesDynamicVersioning = true;
                    }
                    if (string.IsNullOrEmpty(ver) && centralVersions.TryGetValue(id, out var cver))
                    {
                        ver = cver;
                    }
                    if (seenPkgRefs.Add(id))
                    {
                        packageRefs.Add((id, string.IsNullOrEmpty(ver) ? null : ver));
                    }
                }

                var projectRefs = new List<string>();
                var seenProjRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rawProjRefs = ReadJsonString(item, "ProjectRefs") ?? string.Empty;
                foreach (var entry in rawProjRefs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        var norm = Path.GetFullPath(entry);
                        if (seenProjRefs.Add(norm))
                        {
                            projectRefs.Add(norm);
                        }
                    }
                    catch
                    {
                        // Ignore invalid or unresolvable project reference paths.
                    }
                }

                var frameworkRefs = new List<string>();
                var seenFwRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rawFwRefs = ReadJsonString(item, "FrameworkRefs") ?? string.Empty;
                foreach (var entry in rawFwRefs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var pipe = entry.IndexOf('|');
                    var fwId = (pipe >= 0 ? entry[..pipe] : entry).Trim();
                    var implicitFlag = (pipe >= 0 ? entry[(pipe + 1)..] : string.Empty).Trim();
                    if (string.IsNullOrEmpty(fwId) ||
                        string.Equals(implicitFlag, "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fwId, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (seenFwRefs.Add(fwId))
                    {
                        frameworkRefs.Add(fwId);
                    }
                }

                var tfms = new List<string>();
                var seenTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddEvalTfm(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw)) { return; }
                    foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!part.Contains("$(", StringComparison.Ordinal) && seenTfms.Add(part))
                        {
                            tfms.Add(part);
                        }
                    }
                }
                AddEvalTfm(ReadJsonString(item, "TargetFramework"));
                AddEvalTfm(ReadJsonString(item, "TargetFrameworks"));

                var rawPkgVer = ReadJsonString(item, "PackageVersion")?.Trim();
                var rawVer = ReadJsonString(item, "Version")?.Trim();
                var versionSuffix = ReadJsonString(item, "VersionSuffix")?.Trim();
                var candidateVer = !string.IsNullOrWhiteSpace(rawPkgVer) ? rawPkgVer : rawVer;
                string? resolvedVersion = null;
                if (!string.IsNullOrWhiteSpace(candidateVer) &&
                    !candidateVer.Contains("$(", StringComparison.Ordinal) &&
                    (!string.Equals(candidateVer, "1.0.0", StringComparison.OrdinalIgnoreCase) ||
                     !string.IsNullOrWhiteSpace(versionSuffix) ||
                     HasExplicitProjectVersionDeclaration(fullPath, repoRoot, usesDynamicVersioning)))
                {
                    resolvedVersion = candidateVer;
                }

                var sdk = "Microsoft.NET.Sdk";
                try
                {
                    var rootSdk = XDocument.Load(fullPath).Root?.Attribute("Sdk")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(rootSdk)) { sdk = rootSdk; }
                }
                catch
                {
                    // Fall back to default SDK if project XML cannot be read.
                }
                var usingWebSdk = (ReadJsonString(item, "UsingMicrosoftNETSdkWeb") ?? string.Empty)
                    .Contains("true", StringComparison.OrdinalIgnoreCase);
                if (usingWebSdk || frameworkRefs.Any(f => f.Equals("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase)))
                {
                    sdk = "Microsoft.NET.Sdk.Web";
                }

                var assemblyName = ReadJsonString(item, "AssemblyName")?.Trim();
                var packageId = ReadJsonString(item, "PackageId")?.Trim();

                result[fullPath] = new EvaluatedProjectMetadata(
                    FullPath: fullPath,
                    IsPackable: isPackable,
                    IsTestProject: isTest,
                    PackageId: string.IsNullOrWhiteSpace(packageId) ? null : packageId,
                    AssemblyName: string.IsNullOrWhiteSpace(assemblyName) ? null : assemblyName,
                    Version: resolvedVersion,
                    OutputType: string.IsNullOrWhiteSpace(outputType) ? null : outputType,
                    Sdk: sdk,
                    TargetFrameworks: tfms,
                    ProjectReferences: projectRefs,
                    PackageReferences: packageRefs,
                    FrameworkReferences: frameworkRefs,
                    CentralPackageVersions: centralVersions);
            }
        }
        catch
        {
            // Fall back to condition-aware static XML parsing for any project MSBuild could not evaluate.
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }

        return result;
    }

    // Run-action metadata for one project: MSBuild-evaluated values when available, otherwise a
    // condition-aware static reading of the project file and its Directory.*.props ancestors.
    public static RunActionProjectMeta CreateProjectMeta(
        string root,
        string projPath,
        ProjectInfo info,
        EvaluatedProjectMetadata? evaluated,
        StaticProjectPropsReader props)
    {
        RunActionProjectMeta meta;

        if (evaluated is { } evalMeta)
        {
            var effectiveAssemblyName = evalMeta.AssemblyName ?? info.AssemblyName;
            var effectivePackageId = evalMeta.PackageId ?? (string.IsNullOrWhiteSpace(info.PackageId) ? effectiveAssemblyName : info.PackageId);
            var effectiveIsTest = info.IsTest || evalMeta.IsTestProject;
            meta = new RunActionProjectMeta
            {
                FullPath = projPath,
                RelPath = Rel(root, projPath),
                AssemblyName = effectiveAssemblyName,
                PackageId = effectivePackageId,
                IsPackable = !effectiveIsTest && evalMeta.IsPackable,
                IsTest = effectiveIsTest,
                Version = evalMeta.Version,
                Sdk = evalMeta.Sdk
            };
            meta.TargetFrameworks.AddRange(evalMeta.TargetFrameworks.Count > 0 ? evalMeta.TargetFrameworks : info.TargetFrameworks);
            foreach (var kvp in evalMeta.CentralPackageVersions)
            {
                meta.CentralPackageVersions[kvp.Key] = kvp.Value;
            }
            meta.PackageReferences.AddRange(evalMeta.PackageReferences);
            meta.ProjectReferences.AddRange(evalMeta.ProjectReferences);
            meta.FrameworkReferences.AddRange(evalMeta.FrameworkReferences);
        }
        else
        {
            string? inheritedVersion = null;
            bool? inheritedIsPackable = null;
            var projectCentralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projDir = Path.GetDirectoryName(projPath);
            if (projDir is not null)
            {
                foreach (var dir in props.GetAncestorChain(projDir))
                {
                    var bp = props.ReadDirectoryBuildProps(dir);
                    if (bp.Version is not null) { inheritedVersion = bp.Version; }
                    if (bp.IsPackable.HasValue) { inheritedIsPackable = bp.IsPackable.Value; }
                    foreach (var kvp in props.ReadDirectoryPackagesProps(dir))
                    {
                        projectCentralVersions[kvp.Key] = kvp.Value;
                    }
                }
            }

            meta = new RunActionProjectMeta
            {
                FullPath = projPath,
                RelPath = Rel(root, projPath),
                AssemblyName = info.AssemblyName,
                PackageId = string.IsNullOrWhiteSpace(info.PackageId) ? info.AssemblyName : info.PackageId,
                IsPackable = !info.IsTest && (inheritedIsPackable ?? true),
                IsTest = info.IsTest,
                Version = inheritedVersion
            };
            meta.TargetFrameworks.AddRange(info.TargetFrameworks.Count > 0
                ? info.TargetFrameworks
                : ResolveProjectTargetFrameworks(info, root, "Release"));
            foreach (var kvp in projectCentralVersions)
            {
                meta.CentralPackageVersions[kvp.Key] = kvp.Value;
            }

            try
            {
                var xdoc = XDocument.Load(projPath);
                var sdkAttr = xdoc.Root?.Attribute("Sdk")?.Value?.Trim();
                if (!string.IsNullOrEmpty(sdkAttr)) { meta.Sdk = sdkAttr; }
                bool? explicitPackable = null;
                var isExe = false;
                var packAsTool = false;
                foreach (var el in xdoc.Descendants())
                {
                    switch (el.Name.LocalName)
                    {
                        case "IsPackable":
                            if (!IsInsideConditionalElement(el) && bool.TryParse(el.Value.Trim(), out var packable))
                            {
                                explicitPackable = packable;
                            }
                            break;
                        case "PackAsTool":
                            if (!IsInsideConditionalElement(el) && bool.TryParse(el.Value.Trim(), out var tool))
                            {
                                packAsTool = tool;
                            }
                            break;
                        case "OutputType":
                            if (!IsInsideConditionalElement(el) &&
                                (el.Value.Trim().Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                                 el.Value.Trim().Equals("WinExe", StringComparison.OrdinalIgnoreCase)))
                            {
                                isExe = true;
                            }
                            break;
                        case "Version":
                        case "PackageVersion":
                        case "VersionPrefix":
                            // Project properties only: a PackageReference <Version> child is item metadata.
                            if (el.Parent?.Name.LocalName == "PropertyGroup" && !IsInsideConditionalElement(el) &&!string.IsNullOrWhiteSpace(el.Value) && !el.Value.Contains("$("))
                            {
                                meta.Version = el.Value.Trim();
                            }
                            break;
                        case "PackageReference":
                            var pkgId = el.Attribute("Include")?.Value?.Trim();
                            var pkgVer = el.Attribute("Version")?.Value?.Trim() ?? el.Element(el.Name.Namespace + "Version")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(pkgId))
                            {
                                if (string.IsNullOrEmpty(pkgVer) && meta.CentralPackageVersions.TryGetValue(pkgId, out var cver))
                                {
                                    pkgVer = cver;
                                }
                                meta.PackageReferences.Add((pkgId, pkgVer));
                            }
                            break;
                        case "ProjectReference":
                            var relRef = el.Attribute("Include")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(relRef))
                            {
                                var normalizedRef = relRef.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                                var fullRef = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projPath)!, normalizedRef));
                                meta.ProjectReferences.Add(fullRef);
                            }
                            break;
                        case "FrameworkReference":
                            var fw = el.Attribute("Include")?.Value?.Trim();
                            if (!string.IsNullOrEmpty(fw))
                            {
                                meta.FrameworkReferences.Add(fw);
                                if (fw.Equals("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase))
                                {
                                    meta.Sdk = "Microsoft.NET.Sdk.Web";
                                }
                            }
                            break;
                    }
                }

                if (!meta.IsTest)
                {
                    meta.IsPackable = explicitPackable ?? (!(isExe && !packAsTool) && (inheritedIsPackable ?? true));
                }
            }
            catch
            {
                // Ignore unreadable project XML and keep inherited metadata.
            }
        }

        return meta;
    }
}
