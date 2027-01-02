using System.Text.Json.Nodes;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;
using Codebelt.Agentic.Cli.Installation;

namespace Agentic.Evals;

/// <summary>Where the evaluated <c>Codebelt.Agentic.Cli</c> comes from.</summary>
internal enum AgenticCliSource
{
    /// <summary>Packed from the sources of an Agentic checkout.</summary>
    Checkout,

    /// <summary>The package that the running tool itself was acquired as.</summary>
    Acquired,
}

/// <summary>
/// The packed tool under evaluation, and how one arm's isolated home resolves it. <paramref name="feed"/> is a private directory to
/// delete afterwards, <paramref name="build"/> the version that the packed tool must report, and
/// <paramref name="isExplicit"/> whether the caller named the version.
/// </summary>
internal sealed class AgenticCliPackage(string? feed, string package, string build, AgenticCliSource source, bool isExplicit = false) : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The manifest record. The digest identifies the bytes; <c>build</c> and <c>source_fingerprint</c> identify the sources, so two
    /// builds that share a version stay distinguishable. It holds no path and no configured source.
    /// </summary>
    public JsonObject Record { get; } = new()
    {
        ["required"] = true,
        ["package_id"] = AgenticCliEvidence.PackageId,
        ["version"] = Path.GetFileNameWithoutExtension(package)[(AgenticCliEvidence.PackageId.Length + 1)..],
        ["build"] = build,
        ["kind"] = build.Contains(AgenticCliBuild.LocalMarker, StringComparison.Ordinal) ? AgenticCliEvidence.Development : "published",
        ["source_fingerprint"] = build.Split(AgenticCliBuild.LocalMarker) is [_, var fingerprint] ? fingerprint : null,
        ["sha256"] = EvalPaths.FileSha256Hex(package),
        ["source"] = source == AgenticCliSource.Checkout ? "checkout" : "acquired",
        ["selection"] = isExplicit ? "explicit" : "default",
    };

    public static bool IsUsedBy(string skillDirectory) =>
        EvalPreparationCommand.EnumerateSkillFiles(skillDirectory)
            .Where(file => Path.GetExtension(file) is ".md" or ".json" or ".cs")
            .Any(file => AgenticCliVersion.UsesAgenticCli(File.ReadAllText(Path.Combine(skillDirectory, file))));

    /// <summary>
    /// The package that <c>skill-evaluations</c> evaluates with: the one it was acquired as or, for a copy that was built and
    /// not installed, a build of the checkout around it. It never falls back to another one.
    /// </summary>
    /// <param name="installation">The running tool.</param>
    /// <param name="baseDirectory">The directory that the running tool was loaded from.</param>
    /// <param name="skillDirectory">The candidate skill. Inside an Agentic checkout, it is evaluated with the tool of that checkout.</param>
    /// <param name="version">The explicitly selected version, which accepts a tool that differs from the skill's checkout.</param>
    /// <param name="cancellationToken">Cancels packing.</param>
    public static async Task<AgenticCliPackage> ResolveAsync(ToolInstallation installation, string baseDirectory, string skillDirectory, string? version, CancellationToken cancellationToken)
    {
        var skillCheckout = FindCheckout(skillDirectory);
        if (installation.Origin == ToolOrigin.Unpackaged)
        {
            var checkout = FindCheckout(baseDirectory) ?? throw new InvalidOperationException(
                $"This skill runs {AgenticCliEvidence.PackageId}, but the running copy is neither an installed package nor a build inside an Agentic checkout, so the tool under evaluation cannot be identified. Nothing was prepared. Run the evaluation through 'dnx {AgenticCliEvidence.PackageId} --yes -- skill-evaluations'.");
            if (version is null && skillCheckout is not null && AgenticCliBuild.Fingerprint(skillCheckout) is var expected && AgenticCliBuild.Fingerprint(checkout) is var actual && expected != actual)
                throw Mismatch($"a checkout with the CLI sources {actual}", expected);
            return await RepositoryEvalPackage.PackAgenticCliAsync(checkout, version, cancellationToken).ConfigureAwait(false);
        }

        var directory = FindPackageDirectory(baseDirectory);
        var package = directory is null ? null : Path.Combine(directory.FullName, $"{directory.Parent!.Name}.{directory.Name}.nupkg");
        if (!File.Exists(package))
            throw new InvalidOperationException($"The {AgenticCliEvidence.PackageId} {installation.Version} package that is running is missing from its NuGet cache, so the candidate cannot receive it. Nothing was prepared. Run 'dnx {AgenticCliEvidence.PackageId} {AgenticCliVersion.RefreshOption} --yes -- --version' to acquire it again.");
        if (version is not null)
        {
            if (version != installation.Version && version != directory!.Name)
                throw new ArgumentException($"--cli-version {version} is not the running {AgenticCliEvidence.PackageId} {installation.Version}. Run that version instead: dnx {AgenticCliEvidence.PackageId}@{version.Split('+')[0]} --yes -- skill-evaluations.");
        }
        else if (skillCheckout is not null && AgenticCliBuild.Fingerprint(skillCheckout) is var expected && !installation.Version.EndsWith(AgenticCliBuild.LocalMarker + expected, StringComparison.Ordinal))
        {
            throw Mismatch($"{AgenticCliEvidence.PackageId} {installation.Version}", expected, directory!.Name);
        }

        return new AgenticCliPackage(null, package, installation.Version, AgenticCliSource.Acquired, version is not null);
    }

    /// <summary>
    /// Copies the package into <c>home/agentic-cli/</c> and writes the user-level NuGet configuration of that isolated home
    /// (<c>~/.nuget/NuGet</c>, and <c>%APPDATA%\NuGet</c> as the Windows runners map it): nuget.org for every package, and
    /// the local source for <c>Codebelt.Agentic.Cli</c> alone. Sources are relative to each file, so the package moves.
    /// </summary>
    public void Stage(string homeDirectory)
    {
        var local = Directory.CreateDirectory(Path.Combine(homeDirectory, AgenticCliEvidence.StagedDirectory)).FullName;
        File.Copy(package, Path.Combine(local, $"{AgenticCliEvidence.PackageId}.{Record["version"]}.nupkg"), overwrite: true);
        foreach (var (directory, feedPath) in new[] { (Path.Combine(".nuget", "NuGet"), "../../agentic-cli"), (Path.Combine("AppData", "Roaming", "NuGet"), "../../../agentic-cli") })
        {
            var path = Path.Combine(homeDirectory, directory, "NuGet.Config");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            EvalPaths.WriteUtf8Lf(path, $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
                    <add key="agentic-cli" value="{feedPath}" />
                  </packageSources>
                  <packageSourceMapping>
                    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                    <packageSource key="agentic-cli"><package pattern="Codebelt.Agentic.Cli" /></packageSource>
                  </packageSourceMapping>
                </configuration>

                """);
        }
    }

    /// <summary>
    /// Runs the documented versionless command in a scratch copy of a candidate home, with the environment that a worker gets, and
    /// requires the intended build and the intended bytes. It costs no model session, so a wrong tool is found before one is paid for.
    /// </summary>
    public async Task VerifyResolutionAsync(CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("agentic-eval-cli-probe-");
        try
        {
            var work = root.CreateSubdirectory("repo").FullName;
            var home = root.CreateSubdirectory("home").FullName;
            Stage(home);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "prompt.md"), "probe\n", cancellationToken).ConfigureAwait(false);
            var run = Path.Combine(root.FullName, "run.json");
            EvalPaths.WriteJsonFile(run, RunnerContracts.BuildRunManifest("probe", "probe", 1, 1, "probe", "without_skill", [], EvalPaths.TreeSha256Hex(work)!, null, false, "none", "", "", "", null));
            var environment = RunnerEnvironment.CreateShellEnvironment(RunnerContracts.ResolveRunContract(run));
            Directory.CreateDirectory(environment["TEMP"]);
            environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
            environment["DOTNET_NOLOGO"] = "1";
            environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            var dotnet = RunnerEnvironment.ResolveExternalCommand("dotnet") ?? throw new InvalidOperationException("dotnet is not on PATH, so no worker could run the CLI.");
            var result = await RunnerEnvironment.InvokeProcessAsync(dotnet.FileName, [.. dotnet.Prefix, "dnx", AgenticCliEvidence.PackageId, "--yes", "--", "--version"], work, environment,
                timeoutSeconds: (int)ProbeTimeout.TotalSeconds, ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var reported = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            var packages = AgenticCliEvidence.Observe(home, null)["packages"] as JsonArray;
            if (result.ExitCode != 0 || reported != build || packages is not { Count: 1 } || packages[0]!["sha256"]?.ToString() != Record["sha256"]!.ToString())
            {
                var failure = result.TimedOut ? "timeout" : $"exit {result.ExitCode}";
                var observed = result.ExitCode == 0 ? $"resolved '{reported}'" : $"could not run it ({failure})";
                throw new InvalidOperationException($"CLI provenance failure: an isolated worker home {observed} instead of {AgenticCliEvidence.Describe(Record)}. No evaluation was prepared and no model session was started.");
            }
        }
        finally
        {
            EvalPaths.ClearReadOnlyAttributes(root.FullName);
            IsolatedDotnet.DeleteScratch(root);
        }
    }

    public void Dispose()
    {
        if (feed != null) Directory.Delete(feed, recursive: true);
    }

    /// <summary>The Agentic checkout that contains <paramref name="path"/>, known by the project of the tool.</summary>
    internal static string? FindCheckout(string path)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, AgenticCliVersion.Project))) return directory.FullName;
        }

        return null;
    }

    private static DirectoryInfo? FindPackageDirectory(string baseDirectory)
    {
        for (var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory)); directory?.Parent is { } parent; directory = parent)
        {
            if (parent.Name.Equals(AgenticCliEvidence.PackageId, StringComparison.OrdinalIgnoreCase)) return directory;
        }

        return null;
    }

    private static InvalidOperationException Mismatch(string running, string expected, string? version = null) => new(
        $"CLI provenance failure: the skill belongs to an Agentic checkout whose CLI sources are {expected}, but {running} is running. Evaluating with it would say nothing about that checkout. Nothing was prepared. "
        + "Run the checkout's own build ('dotnet run --project src/Codebelt.Agentic.Cli -c Release -- skill-evaluations ...'), or activate it with the install sync"
        + (version is null ? "." : $", or add '--cli-version {version}' to evaluate with the running package on purpose."));
}
