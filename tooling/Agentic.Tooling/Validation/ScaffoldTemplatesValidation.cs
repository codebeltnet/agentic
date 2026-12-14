using Agentic.Tooling.Packaging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.WorkflowConventions;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Structural, contract, placeholder, and smoke-build validation for <c>dotnet-new-app-slnx</c> and <c>dotnet-new-lib-slnx</c>.
/// </summary>
internal static partial class ScaffoldTemplatesValidation
{
    public static async Task RegisterAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        Func<string, Func<Task>, Task> checkAsync,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        await checkAsync("App skill collects target framework and conditional web_variant",
            () => ValidateAppFormsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App skill documents web-family AppType mapping and package version resolution",
            () => ValidateAppSkillAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Both scaffolds select xUnit 4, Codebelt 12 and native MTP coverage together",
            () => ValidateBothScaffoldsMtpAsync(source, cancellationToken)).ConfigureAwait(false);
        if (source.IsWorkingTree)
        {
            await checkAsync("Generated app and library scaffolds execute Codebelt v12 tests with native MTP artifacts",
                () => ValidateScaffoldMtpExecutionAsync(source, batchResults, cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            diagnostics.WriteLine("[SKIP] Scaffold MTP execution reads working-tree assets; ref validation uses revision-aware template checks only.");
        }

        await checkAsync("App package template uses specific version placeholders",
            () => ValidateAppPackagePlaceholdersAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App shared Directory.Packages.props matches actual app asset PackageReference set",
            () => ValidateAppPackageReferenceParityAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App project templates keep TargetFramework centralized in Directory.Build.props",
            () => ValidateAppCentralizedTargetFrameworkAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App reference guide uses ROOT_NAMESPACE contract and web-family variant mapping",
            () => ValidateAppReferenceGuideAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App web and worker scaffold files exist and README points to real project path",
            () => ValidateAppScaffoldFilesAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App templates import required bootstrapper and hosting namespaces explicitly",
            () => ValidateAppTemplateNamespacesAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App shared assets keep MinVer versioning without package release notes",
            () => ValidateAppMinVerAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Web variant package references stay scoped to the correct variant",
            () => ValidateWebVariantPackagesAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("App dependabot and test environment templates are root-aware and dynamic",
            () => ValidateAppDependabotAndTestEnvironmentsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Scaffolds use root AGENTS.md as the sole agent-instruction contract",
            () => ValidateRootAgentsContractAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Shared .bot assets are tracked and not ignored away",
            () => ValidateSharedBotAssetsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Library skill documents PROJECT_NAME and DOCFX target framework",
            () => ValidateLibrarySkillAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Library forms offer active LTS, active STS, and expanded target framework quick-picks",
            () => ValidateLibraryFormsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Library reference guide uses current-folder scaffolding contract",
            () => ValidateLibraryReferenceGuideAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Library templates use PROJECT_NAME and COMPANY_OR_PERSON correctly",
            () => ValidateLibraryTemplatesAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("BenchmarkDotNet runner wildcard is preserved and benchmark program is file-scoped",
            () => ValidateLibraryBenchmarkRunnerAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    public static async Task RegisterRenderedTemplateChecksAsync(
        RepoSourceReader source,
        Func<string, Func<Task>, Task> checkAsync,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        await checkAsync("Rendered app worker template leaves no unexpected placeholders",
            () => ValidateRenderedAppWorkerPlaceholdersAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Rendered app web-family templates leave no unexpected placeholders and keep variant-specific assets",
            () => ValidateRenderedAppWebPlaceholdersAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Rendered app templates compile in temp smoke-build workspaces",
            () => ValidateRenderedAppSmokeBuildsAsync(source, diagnostics, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Rendered library templates leave no unexpected placeholders",
            () => ValidateRenderedLibraryPlaceholdersAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    internal static bool ShouldRunWorkingTreeScaffoldMtp(RepoSourceReader source) => source.IsWorkingTree;

    private static async Task ValidateAppFormsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var forms = await source.ReadTextAsync("skills/dotnet-new-app-slnx/FORMS.md", cancellationToken).ConfigureAwait(false);
        foreach (var needle in new[]
        {
            "### target_framework",
            "If native structured input widgets are unavailable, fall back to the deterministic plain-text interaction format described in the presentation rules below.",
            "If the user leaves this field blank after seeing that default, accept `{solution_name}` and continue instead of asking again.",
            "Newest generally supported .NET LTS channel",
            "every generally supported non-preview .NET LTS and STS channel",
            "Prefer the host's native structured input controls for every field when they are available.",
            "Start with `Field: <field-name>`",
            "If the user explicitly says `console` or `worker`, preselect that host type and skip asking `app_host_types` again unless the user clearly requested multiple host types.",
            "In plain-text fallback mode, do not add a conversational preamble before a field. Start immediately with `Field: <field-name>`.",
            "compute one quick-pick suggestion per generally supported non-preview `.NET` channel",
            "Include every other supported LTS and STS channel as additional selectable choices",
            "If a field with a `default` or `computed_default` is shown to the user and they leave it blank, treat that as accepting the presented recommended value.",
            "### web_variant",
            "**show_when:** `app_host_types` includes `Web`",
            "Web API (Recommended)",
            "Empty Web",
            "Web App / Razor",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-app-slnx/FORMS.md", forms, needle);
        }
    }

    private static async Task ValidateAppSkillAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var skill = await source.ReadTextAsync("skills/dotnet-new-app-slnx/SKILL.md", cancellationToken).ConfigureAwait(false);
        foreach (var needle in new[]
        {
            "## Non-Negotiable Output Contract",
            "The scaffold is incomplete unless it produces all required artifacts for the selected host types.",
            "the solution file named `{SOLUTION_NAME}.slnx` with the original user-facing casing preserved",
            "If you cannot generate any required artifact from the documented templates and rules, halt and report the mismatch instead of improvising",
            "Treat the scaffold as a fidelity copy of the documented template set, not a \"best effort\" approximation.",
            "## Step 3: Resolve Dynamic Dependency Versions",
            "resolve-package-versions",
            $"{cli} resolve-package-versions --target-framework <TargetFramework> --template-path \"<skill-root>/assets/shared/Directory.Packages.props\"",
            $"{cli} restore-missing-shared-assets --skill-root \"<skill-root>\"",
            $"{cli} validate-workflows --repo-root \"<repo-root>\"",
            "current working directory",
            "If the host does not render native form controls, follow the deterministic plain-text fallback defined in `FORMS.md` instead of improvising your own questioning style.",
            "Consistency matters more than creativity during parameter collection.",
            "If the user already said `console` or `worker`, preselect that host type and continue with the next unresolved field instead of re-asking `app_host_types`.",
            "do not add extra conversational lead-ins between fields.",
            "treat a blank response as accepting that shown value",
            "Web` as the host family",
            "Do **not** substitute vanilla .NET hosting code as a workaround.",
            "`Directory.Packages.props` is the authoritative source of NuGet package versions for the generated app scaffold.",
            "Do **not** inline `Version=` attributes into `.csproj` files or `Directory.Build.props` as a workaround for restore or build issues.",
            "If the lookup step fails, halt and report it instead of guessing.",
            "`TargetFramework` belongs in the generated root `Directory.Build.props`, not in the generated app or test `.csproj` files.",
            "`testenvironments.json` is a required shared scaffold asset. Do **not** silently omit it.",
            "Do not selectively copy only \"key\" shared files.",
            "expect MinVer to report a placeholder pre-release version such as `0.0.0-alpha.0` until the user initializes git and adds a version tag",
            "The solution file must be named `{SOLUTION_NAME}.slnx`, not `{REPO_SLUG}.slnx` and not any lowercased variant.",
            "The `.slnx` file is required even for single-host scaffolds.",
            "Every file listed in `assets/shared.manifest.json` exists in the generated repo at its declared relative path",
            "No generated app or test `.csproj` file introduces `<TargetFramework>`",
            "{AppType} = Web",
            "{AppType} = Api",
            "{AppType} = Mvc",
            "{AppType} = WebApp",
            "Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation",
            "Worker.cs",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-app-slnx/SKILL.md", skill, needle);
        }
    }

    private static async Task ValidateBothScaffoldsMtpAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        string[] requiredPackages =
        [
            "Codebelt.Coverlet.MTP",
            "Microsoft.Testing.Extensions.HangDump",
            "Codebelt.Extensions.Xunit.App",
            "xunit.v3",
            "xunit.v3.runner.console",
        ];
        string[] forbiddenPackages =
        [
            "coverlet.collector",
            "coverlet.msbuild",
            "coverlet.MTP",
            "Microsoft.Testing.Extensions.CodeCoverage",
            "Microsoft.Testing.Extensions.TrxReport",
        ];

        foreach (var (variant, assetVariant) in new[] { ("app", "app"), ("lib", "library") })
        {
            var skillRoot = $"skills/dotnet-new-{variant}-slnx";
            var props = XDocument.Parse(await source.ReadTextAsync($"{skillRoot}/assets/{assetVariant}/Directory.Build.props", cancellationToken).ConfigureAwait(false));
            var packages = XDocument.Parse(await source.ReadTextAsync($"{skillRoot}/assets/shared/Directory.Packages.props", cancellationToken).ConfigureAwait(false));
            using var globalJson = JsonDocument.Parse(await source.ReadTextAsync($"{skillRoot}/assets/shared/global.json", cancellationToken).ConfigureAwait(false));
            using var manifestJson = JsonDocument.Parse(await source.ReadTextAsync($"{skillRoot}/assets/shared.manifest.json", cancellationToken).ConfigureAwait(false));
            var skill = await source.ReadTextAsync($"{skillRoot}/SKILL.md", cancellationToken).ConfigureAwait(false);

            var runner = globalJson.RootElement.TryGetProperty("test", out var testElement) &&
                testElement.TryGetProperty("runner", out var runnerElement)
                ? runnerElement.GetString()
                : null;
            var manifestFiles = ReadManifestFiles(manifestJson.RootElement);
            if (!string.Equals(runner, "Microsoft.Testing.Platform", StringComparison.Ordinal) || !manifestFiles.Contains("global.json", StringComparer.Ordinal))
            {
                throw new InvalidDataException($"{skillRoot} must ship and inventory the SDK MTP runner opt-in.");
            }

            var propRefs = ReadIncludeValues(props, "PackageReference");
            var pkgVersions = ReadIncludeValues(packages, "PackageVersion");
            foreach (var id in requiredPackages)
            {
                if (!propRefs.Contains(id))
                {
                    throw new InvalidDataException($"{skillRoot} Directory.Build.props must reference '{id}'.");
                }

                if (!pkgVersions.Contains(id))
                {
                    throw new InvalidDataException($"{skillRoot} Directory.Packages.props must declare '{id}'.");
                }
            }

            foreach (var id in forbiddenPackages)
            {
                if (propRefs.Contains(id))
                {
                    throw new InvalidDataException($"{skillRoot} Directory.Build.props must not reference '{id}'.");
                }

                if (pkgVersions.Contains(id))
                {
                    throw new InvalidDataException($"{skillRoot} Directory.Packages.props must not declare '{id}'.");
                }
            }

            if (!props.Descendants("UseMicrosoftTestingPlatformRunner").Any(e => string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"{skillRoot} Directory.Build.props must set <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>.");
            }

            if (!propRefs.Contains("MinVer"))
            {
                throw new InvalidDataException($"{skillRoot} Directory.Build.props must reference MinVer.");
            }

            RepoSourceReader.RequireContains(skillRoot, skill, "Consider releases across all major lines.");
            RepoSourceReader.RequireContains(skillRoot, skill, "try the next newest listed stable candidate");
            RepoSourceReader.RequireContains(skillRoot, skill, "--report-xunit-trx --coverlet --coverlet-output-format opencover");

            if (variant == "lib")
            {
                var workflows = await source.ListFilesAsync($"{skillRoot}/assets/shared/.github/workflows", cancellationToken).ConfigureAwait(false);
                foreach (var wf in workflows.Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)))
                {
                    var pipeline = await source.ReadTextAsync($"{skillRoot}/assets/shared/.github/workflows/{wf}", cancellationToken).ConfigureAwait(false);
                    RepoSourceReader.RequireNotContains($"{skillRoot}/{wf}", pipeline, "--report-trx");
                }
            }
        }
    }

    private static async Task ValidateScaffoldMtpExecutionAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        CancellationToken cancellationToken)
    {
        foreach (var (key, scope) in new[] { ("scaffold-mtp-app", "App"), ("scaffold-mtp-lib", "Library") })
        {
            if (batchResults is null || !batchResults.TryGetValue(key, out var batchResult))
            {
                throw new InvalidDataException($"{key} template suite was not executed.");
            }

            var text = string.Join(Environment.NewLine, batchResult.Output);
            if (batchResult.ExitCode != 0)
            {
                throw new InvalidDataException(text);
            }

            RepoSourceReader.RequireContains(key, text, $"[PASS] Scaffold MTP regressions passed ({scope}).");
        }
    }

    private static async Task ValidateAppPackagePlaceholdersAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var raw = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props", cancellationToken).ConfigureAwait(false);
        var doc = XDocument.Parse(raw);
        var versions = doc.Descendants("PackageVersion")
            .ToDictionary(
                e => e.Attribute("Include")?.Value ?? string.Empty,
                e => e.Attribute("Version")?.Value ?? string.Empty,
                StringComparer.Ordinal);

        RepoSourceReader.RequireNotContains("app Directory.Packages.props", raw, "{LATEST}");
        if (!versions.ContainsKey("MinVer"))
        {
            throw new InvalidDataException("app Directory.Packages.props must declare MinVer.");
        }

        if (versions.ContainsKey("BenchmarkDotNet"))
        {
            throw new InvalidDataException("app Directory.Packages.props must not declare BenchmarkDotNet.");
        }

        if (versions.ContainsKey("Codebelt.SharedKernel"))
        {
            throw new InvalidDataException("app Directory.Packages.props must not declare Codebelt.SharedKernel.");
        }

        foreach (var expectedPlaceholder in new[]
        {
            "{CODEBELT_BOOTSTRAPPER_WEB_VERSION}",
            "{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}",
            "{MICROSOFT_ASPNETCORE_MVC_RAZOR_RUNTIMECOMPILATION_VERSION}",
            "{MICROSOFT_EXTENSIONS_HOSTING_VERSION}",
        })
        {
            if (!versions.Values.Contains(expectedPlaceholder, StringComparer.Ordinal))
            {
                throw new InvalidDataException($"app Directory.Packages.props must use version placeholder '{expectedPlaceholder}'.");
            }
        }
    }

    private static async Task ValidateAppPackageReferenceParityAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var packagesDoc = XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props", cancellationToken).ConfigureAwait(false));
        var templatePackages = ReadIncludeValues(packagesDoc, "PackageVersion");

        string[] assetPaths =
        [
            "skills/dotnet-new-app-slnx/assets/app/Directory.Build.props",
            "skills/dotnet-new-app-slnx/assets/app/console.csproj",
            "skills/dotnet-new-app-slnx/assets/app/test.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web-api.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj",
            "skills/dotnet-new-app-slnx/assets/app/webapp.csproj",
            "skills/dotnet-new-app-slnx/assets/app/worker.csproj",
        ];

        var referencedPackages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in assetPaths)
        {
            var doc = XDocument.Parse(await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false));
            referencedPackages.UnionWith(ReadIncludeValues(doc, "PackageReference"));
        }

        var extra = templatePackages.Except(referencedPackages, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var missing = referencedPackages.Except(templatePackages, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (extra.Length > 0)
        {
            throw new InvalidDataException($"app Directory.Packages.props includes unused packages: {string.Join(", ", extra)}");
        }

        if (missing.Length > 0)
        {
            throw new InvalidDataException($"app Directory.Packages.props is missing referenced packages: {string.Join(", ", missing)}");
        }
    }

    private static async Task ValidateAppCentralizedTargetFrameworkAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        string[] projectTemplates =
        [
            "skills/dotnet-new-app-slnx/assets/app/console.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web-api.csproj",
            "skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj",
            "skills/dotnet-new-app-slnx/assets/app/webapp.csproj",
            "skills/dotnet-new-app-slnx/assets/app/worker.csproj",
            "skills/dotnet-new-app-slnx/assets/app/test.csproj",
        ];

        foreach (var path in projectTemplates)
        {
            var doc = XDocument.Parse(await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false));
            if (doc.Descendants("TargetFramework").Any())
            {
                throw new InvalidDataException($"{path} must not declare <TargetFramework>.");
            }
        }
    }

    private static async Task ValidateAppReferenceGuideAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var guide = await source.ReadTextAsync("skills/dotnet-new-app-slnx/references/app.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireNotContains("dotnet-new-app-slnx/references/app.md", guide, "{NS}");
        RepoSourceReader.RequireNotContains("dotnet-new-app-slnx/references/app.md", guide, "{REPO_SLUG}/");
        foreach (var needle in new[]
        {
            "{ROOT_NAMESPACE}.{AppType}",
            "current working directory",
            "do not create an extra solution-named wrapper folder",
            "{SOLUTION_NAME}.slnx",
            "Do **not** derive the `.slnx` filename from `{REPO_SLUG}` or any lowercased variant.",
            "Treat the files shown in this tree as required output, not aspirational examples.",
            "## Required Shared Asset Inventory",
            "Do not cherry-pick only the files that feel essential.",
            "Root `AGENTS.md` is the single generated agent-instruction source.",
            "Even when there is only one host type, still generate the `.slnx` file",
            "Directory.Packages.props` is the authoritative version source for app scaffolds.",
            "Do **not** duplicate `<TargetFramework>` inside the generated app or test `.csproj` files as a workaround.",
            "resolve-package-versions",
            $"{cli} resolve-package-versions --target-framework {{TARGET_FRAMEWORK}} --template-path \"<skill-root>/assets/shared/Directory.Packages.props\"",
            "`testenvironments.json` is required output for the scaffold.",
            "MinVer may report a bootstrap pre-release such as `0.0.0-alpha.0`",
            "Where `{AppType}` maps to the emitted project suffix:",
            "`web-api` (`Web API`)",
            "`web-mvc` (`MVC`)",
            "`webapp` (`Web App / Razor`)",
            "Verify framework assets, ASP.NET Core runtime requirements, dependency ranges, restore, and build for the selected TFM",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-app-slnx/references/app.md", guide, needle);
        }
    }

    private static async Task ValidateAppScaffoldFilesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var worker = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs", cancellationToken).ConfigureAwait(false);
        var web = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs", cancellationToken).ConfigureAwait(false);
        var webApi = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs", cancellationToken).ConfigureAwait(false);
        var mvcController = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs", cancellationToken).ConfigureAwait(false);
        var mvcView = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml", cancellationToken).ConfigureAwait(false);
        var webAppPage = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml", cancellationToken).ConfigureAwait(false);
        var readme = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/README.md", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("worker/Worker.cs", worker, "BackgroundService");
        RepoSourceReader.RequireContains("worker/Worker.cs", worker, "logger.LogInformation(\"Worker running at: {Time}\"");
        RepoSourceReader.RequireContains("web/Program.minimal.cs", web, "Hello from {ROOT_NAMESPACE}.{AppType}.");
        RepoSourceReader.RequireContains("web-api/Program.minimal.cs", webApi, "builder.Services.AddEndpointsApiExplorer();");
        RepoSourceReader.RequireContains("web-mvc/HomeController.cs", mvcController, "IActionResult Index()");
        RepoSourceReader.RequireContains("web-mvc/Views/Home/Index.cshtml", mvcView, "starter MVC page");
        RepoSourceReader.RequireContains("webapp/Pages/Index.cshtml", webAppPage, "starter Razor page");
        RepoSourceReader.RequireContains("app shared README", readme, "src/{ROOT_NAMESPACE}.{AppType}/{ROOT_NAMESPACE}.{AppType}.csproj");
        RepoSourceReader.RequireNotContains("app shared README", readme, "src/{ROOT_NAMESPACE}.{SOLUTION_NAME}.App");
    }

    private static async Task ValidateAppTemplateNamespacesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        (string Path, string[] Usings)[] expectations =
        [
            ("skills/dotnet-new-app-slnx/assets/app/console/Program.minimal.cs", ["using Codebelt.Bootstrapper.Console;", "using Microsoft.Extensions.Hosting;"]),
            ("skills/dotnet-new-app-slnx/assets/app/console/Program.startup.cs", ["using Codebelt.Bootstrapper.Console;"]),
            ("skills/dotnet-new-app-slnx/assets/app/console/Startup.cs", ["using Codebelt.Bootstrapper.Console;"]),
            ("skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs", ["using Codebelt.Bootstrapper.Worker;", "using Microsoft.Extensions.DependencyInjection;"]),
            ("skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs", ["using Microsoft.Extensions.Hosting;", "using Microsoft.Extensions.Logging;"]),
            ("skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs", ["using Codebelt.Bootstrapper.Web;"]),
            ("skills/dotnet-new-app-slnx/assets/app/web/Program.startup.cs", ["using Codebelt.Bootstrapper.Web;"]),
            ("skills/dotnet-new-app-slnx/assets/app/web/Startup.cs", ["using Codebelt.Bootstrapper.Web;"]),
        ];

        foreach (var (path, usings) in expectations)
        {
            var content = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            foreach (var required in usings)
            {
                RepoSourceReader.RequireContains(path, content, required);
            }
        }
    }

    private static async Task ValidateAppMinVerAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-new-app-slnx/SKILL.md", cancellationToken).ConfigureAwait(false);
        var buildProps = XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/Directory.Build.props", cancellationToken).ConfigureAwait(false));
        var agents = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/AGENTS.md", cancellationToken).ConfigureAwait(false);
        var targetsRaw = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/Directory.Build.targets", cancellationToken).ConfigureAwait(false);
        var targets = XDocument.Parse(targetsRaw);

        RepoSourceReader.RequireContains("dotnet-new-app-slnx/SKILL.md", skill, "MinVer");
        var hasPrivateMinVer = buildProps.Descendants("PackageReference").Any(e =>
            string.Equals(e.Attribute("Include")?.Value, "MinVer", StringComparison.Ordinal) &&
            string.Equals(e.Attribute("PrivateAssets")?.Value, "all", StringComparison.Ordinal));
        if (!hasPrivateMinVer)
        {
            throw new InvalidDataException("app Directory.Build.props must declare <PackageReference Include=\"MinVer\" PrivateAssets=\"all\" />.");
        }

        RepoSourceReader.RequireContains("app shared AGENTS.md", agents, "MinVer for semantic versioning from Git tags");
        if (!targets.Descendants("Target").Any(t => string.Equals(t.Attribute("AfterTargets")?.Value, "MinVer", StringComparison.Ordinal)))
        {
            throw new InvalidDataException("app shared Directory.Build.targets must contain a Target with AfterTargets=\"MinVer\".");
        }

        RepoSourceReader.RequireContains("app shared Directory.Build.targets", targetsRaw, "$(MinVerMajor).$(MinVerMinor).$(MinVerPatch)");
        RepoSourceReader.RequireNotContains("app shared Directory.Build.targets", targetsRaw, "PackageReleaseNotes");
    }

    private static async Task ValidateWebVariantPackagesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var web = ReadIncludeValues(XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web.csproj", cancellationToken).ConfigureAwait(false)), "PackageReference");
        var webApi = ReadIncludeValues(XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web-api.csproj", cancellationToken).ConfigureAwait(false)), "PackageReference");
        var mvc = ReadIncludeValues(XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj", cancellationToken).ConfigureAwait(false)), "PackageReference");
        var webApp = ReadIncludeValues(XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/webapp.csproj", cancellationToken).ConfigureAwait(false)), "PackageReference");

        if (web.Contains("Microsoft.AspNetCore.OpenApi") || web.Contains("Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation"))
        {
            throw new InvalidDataException("web.csproj must not include OpenApi or Razor RuntimeCompilation.");
        }

        if (!webApi.Contains("Microsoft.AspNetCore.OpenApi") || webApi.Contains("Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation"))
        {
            throw new InvalidDataException("web-api.csproj must include Microsoft.AspNetCore.OpenApi and exclude Razor RuntimeCompilation.");
        }

        if (!mvc.Contains("Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation"))
        {
            throw new InvalidDataException("web-mvc.csproj must include Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation.");
        }

        if (!webApp.Contains("Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation"))
        {
            throw new InvalidDataException("webapp.csproj must include Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation.");
        }
    }

    private static async Task ValidateAppDependabotAndTestEnvironmentsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var dependabot = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/.github/dependabot.yml", cancellationToken).ConfigureAwait(false);
        var testEnvRaw = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/testenvironments.json", cancellationToken).ConfigureAwait(false);
        using var _ = JsonDocument.Parse(testEnvRaw);

        RepoSourceReader.RequireContains("app dependabot", dependabot, "directory: \"/\"");
        RepoSourceReader.RequireNotContains("app dependabot", dependabot, "directory: \"/src\"");
        RepoSourceReader.RequireNotContains("app dependabot", dependabot, "directory: \"/test\"");
        RepoSourceReader.RequireContains("app testenvironments", testEnvRaw, "{UBUNTU_TESTRUNNER_TAG}");
        RepoSourceReader.RequireNotContains("app testenvironments", testEnvRaw, "net8.0.418-9.0.311-10.0.103");
    }

    private static async Task ValidateRootAgentsContractAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        (string Name, string Sha256)[] exampleFingerprints =
        [
            ("Test base class", "012d43cf12061e11b6fb48e9d5ea626c74cae88ef6135004a2a385987b03a521"),
            ("SUT namespace", "a24a677782f828334f2db99675b00d38e3dc90889708c569321a6940f507eb73"),
            ("Test namespace", "29b6b2b7df834abcb11e041c22d782ee28c73b822a1e1249d57db3f98eda230b"),
            ("Prohibited namespace suffixes", "cabca654e9537279a41a44ed2ddac898df452c23b7275058ba0472629030bf80"),
            ("Test RootNamespace", "738f4c243659999de5eae5097c2bdbc59a517bfc52bbe1b3fc89742857cef2b1"),
            ("Representative xUnit test", "952f35063bbca4591295470d69295f6f7ca91acc37334a1b88e1abfe0fe5e3a9"),
            ("Benchmark namespace", "03c3ab7c997a7161be2a6197c200006b8b53107bcc6aa857e2ed37a6c0b6893d"),
            ("Representative BenchmarkDotNet benchmark", "c97ab4eeb269f5fc9763e8f6c29fa53b8db491e00b6dec5adfaa5dc88cb6423e"),
            ("Representative XML documentation", "74048eafb0581dccfb6505e87bb5aa738d749c3f45bad45627718845c637b434"),
        ];

        (string Heading, string[] Details)[] detailContracts =
        [
            ("### File and Namespace Organization", ["YourProject.Foo.Tests assembly", "YourProject.Foo.FunctionalTests assembly", "BooTest", "automatically", "type discovery and XML doc links", "SUT <-> test pairs"]),
            ("#### Preferred Pattern", ["Public Facade Testing", "Public API Proxy Testing", "**Description:**"]),
            ("#### Example Mapping", ["**Internal helper:**", "**Public API:**", "**Test strategy:**", "DelimitedString.Create()"]),
            ("#### Benefits", ["Avoids exposing internal types", "real-world usage patterns", "strong encapsulation", "resilient to internal refactoring"]),
            ("#### When to Apply", ["fully exercised", "sufficient coverage", "solely as a helper"]),
            ("## Code Coverage", ["Test classes or test methods", "Production code", "Configuration code", "Any other code path"]),
            ("### Coverage Rationale", ["false confidence", "refactor the code", "Every executable line"]),
            ("### Coverage Alternatives", ["**Untestable code paths**", "**External dependencies**", "**Configuration-only code**", "**Generated or third-party code**", "dedicated vendor folders"]),
            ("### Structure and Best Practices", ["micro, mid and macro", "network, disk, DB", "do not include them in CI", "custom counters"]),
            ("### Additional XML Documentation Guidelines", ["Gets or sets", "Initializes a new instance of", "Provides", "Represents", "options/settings classes", "table format"]),
        ];

        string[] semanticNeedles =
        [
            "xunit.v3", "Codebelt.Extensions.Xunit.App base classes", "Codebelt.Extensions.Xunit",
            "ITestOutputHelper", "base(output)", "TestOutput.WriteLine", "[Fact]", "[Theory]", "[InlineData]",
            "ShouldReturnTrue_WhenConditionIsMet", "Assert.Equal", "System Under Test (SUT)", "RootNamespace",
            "dummies, fakes, stubs and spies", "Moq", "virtual or abstract", "JsonMarshaller",
            "public APIs", "observable behavior", "BenchmarkDotNet", "*.Benchmarks", "*Benchmark*.cs",
            "tuning/", "[MemoryDiagnoser]", "BenchmarkLogicalGroupRule.ByCategory", "[Params]",
            "[GlobalSetup]", "[IterationSetup]", "Baseline = true", "Description", "allocations",
            "All public APIs must have XML documentation comments", "public and protected classes", "<summary>", "<param>", "<returns>", "<typeparam>", "<value>",
            "<remarks>", "<list type=\"table\">", "<seealso cref=", "<see cref=", "<paramref name=", "<exception cref=",
        ];

        string[] semanticPatterns =
        [
            @"Always inherit from the `Test` base class",
            @"Do NOT add `using Xunit\.Abstractions`",
            @"namespace of a test file MUST match the namespace of the System Under Test",
            @"\*\*Do not\*\* use `InternalsVisibleTo`",
            @"Do not use `ExcludeFromCodeCoverage` attribute on any code",
            @"Never mock IMarshaller; always use a new instance of JsonMarshaller",
        ];

        var utf8NoBom = new UTF8Encoding(false);
        foreach (var variant in new[] { "app", "lib" })
        {
            var skillRoot = $"skills/dotnet-new-{variant}-slnx";
            using var manifestJson = JsonDocument.Parse(await source.ReadTextAsync($"{skillRoot}/assets/shared.manifest.json", cancellationToken).ConfigureAwait(false));
            var manifestFiles = ReadManifestFiles(manifestJson.RootElement);
            var sharedFiles = await source.ListFilesAsync($"{skillRoot}/assets/shared", cancellationToken).ConfigureAwait(false);

            if (manifestFiles.Count(path => path == "AGENTS.md") != 1)
            {
                throw new InvalidDataException($"{skillRoot} must inventory exactly one root AGENTS.md.");
            }

            if (!manifestFiles.Order(StringComparer.Ordinal).SequenceEqual(sharedFiles.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                var missing = sharedFiles.Except(manifestFiles, StringComparer.Ordinal);
                var extra = manifestFiles.Except(sharedFiles, StringComparer.Ordinal);
                throw new InvalidDataException($"{skillRoot} shared manifest and assets disagree. Missing in manifest: [{string.Join(", ", missing)}]; extra in manifest: [{string.Join(", ", extra)}]");
            }

            foreach (var path in manifestFiles.Concat(sharedFiles))
            {
                if (path.EndsWith("copilot-instructions.md", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"{skillRoot} must not emit a Copilot-specific instruction file: {path}");
                }

                if (path.EndsWith("ci-pipeline.yml", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("Dockerfile.docfx", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"{skillRoot} must not ship or restore obsolete asset: {path}");
                }
            }

            var agents = await source.ReadTextAsync($"{skillRoot}/assets/shared/AGENTS.md", cancellationToken).ConfigureAwait(false);
            var renderedAgents = RepoSourceReader.ApplyReplacements(agents, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{SOLUTION_NAME}"] = "GovernanceFixture",
                ["{PROJECT_NAME}"] = "GovernanceFixture.Library",
                ["{ROOT_NAMESPACE}"] = "GovernanceFixture",
                ["{TARGET_FRAMEWORK}"] = "net10.0",
                ["{TARGET_FRAMEWORKS}"] = "net10.0",
            });
            RepoSourceReader.RequireNoUnexpectedPlaceholders($"{skillRoot} rendered AGENTS.md", renderedAgents, "{TOptions}");
            RepoSourceReader.RequireMatch($"{skillRoot} AGENTS.md", agents, "^# Agent Instructions");
            if (VendorFrontmatterPattern().IsMatch(agents) || agents.Contains("Copilot", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{skillRoot} AGENTS.md must be ordinary, vendor-neutral Markdown without instruction frontmatter.");
            }

            var headings = HeadingPattern().Matches(agents).Select(m => m.Value.Trim()).ToArray();
            if (headings.GroupBy(h => h, StringComparer.Ordinal).Any(g => g.Count() > 1))
            {
                throw new InvalidDataException($"{skillRoot} AGENTS.md contains duplicate sections.");
            }

            foreach (var needle in semanticNeedles)
            {
                RepoSourceReader.RequireContains($"{skillRoot} AGENTS.md", agents, needle);
            }

            foreach (var pattern in semanticPatterns)
            {
                RepoSourceReader.RequireMatch($"{skillRoot} AGENTS.md", agents, pattern);
            }

            var actualFingerprints = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match block in FencedCodeBlockPattern().Matches(agents))
            {
                var lines = block.Groups["code"].Value.ReplaceLineEndings("\n").Split('\n')
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0);
                var normalized = string.Join('\n', lines);
                var hash = Convert.ToHexString(SHA256.HashData(utf8NoBom.GetBytes(normalized))).ToLowerInvariant();
                actualFingerprints.Add(hash);
            }

            foreach (var (name, hash) in exampleFingerprints)
            {
                if (!actualFingerprints.Contains(hash))
                {
                    throw new InvalidDataException($"{skillRoot} AGENTS.md lost or altered the complete '{name}' example.");
                }
            }

            foreach (var (heading, details) in detailContracts)
            {
                var section = Regex.Match(agents, @"(?ms)^" + Regex.Escape(heading) + @"\r?\n(?<body>.*?)(?=^#{1,4} |\z)", RegexOptions.CultureInvariant);
                if (!section.Success)
                {
                    throw new InvalidDataException($"{skillRoot} AGENTS.md is missing '{heading}'.");
                }

                foreach (var detail in details)
                {
                    RepoSourceReader.RequireContains($"{skillRoot} AGENTS.md {heading}", section.Groups["body"].Value, detail);
                }
            }

            if (variant == "app")
            {
                RepoSourceReader.RequireContains($"{skillRoot} AGENTS.md", agents, "FunctionalTests");
                RepoSourceReader.RequireContains($"{skillRoot} AGENTS.md", agents, "Benchmarking is optional");
            }
            else
            {
                foreach (var needle in new[] { "tooling/", "reports/", ".docfx/api/namespaces/" })
                {
                    RepoSourceReader.RequireContains($"{skillRoot} AGENTS.md", agents, needle);
                }
            }

            var skill = await source.ReadTextAsync($"{skillRoot}/SKILL.md", cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains($"{skillRoot} SKILL.md", skill, "single generated agent-instruction source");
            var referenceName = variant == "app" ? "app" : "library";
            var guide = await source.ReadTextAsync($"{skillRoot}/references/{referenceName}.md", cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains($"{skillRoot} reference", guide, "single generated agent-instruction source");
            if (variant == "app")
            {
                foreach (var file in manifestFiles)
                {
                    RepoSourceReader.RequireContains($"{skillRoot} shared inventory reference", guide, file);
                }
            }

            var bot = await source.ReadTextAsync($"{skillRoot}/assets/shared/.bot/README.md", cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains($"{skillRoot} .bot README", bot, "The `.bot/README.md` file itself is intentionally tracked in source control.");
            RepoSourceReader.RequireContains($"{skillRoot} .bot README", bot, "All other `.bot/` working material remains local-only and excluded from source control.");
            RepoSourceReader.RequireContains($"{skillRoot} .bot README", bot, "Move only finalized, non-confidential guidance into `AGENTS.md`.");

            foreach (var path in await source.ListFilesAsync(skillRoot, cancellationToken).ConfigureAwait(false))
            {
                var ext = Path.GetExtension(path);
                if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var content = await source.ReadTextAsync($"{skillRoot}/{path}", cancellationToken).ConfigureAwait(false);
                if (VendorLeakagePattern().IsMatch(content))
                {
                    throw new InvalidDataException($"{skillRoot}/{path} still contains vendor-specific scaffold instruction semantics.");
                }
            }
        }
    }

    private static async Task ValidateSharedBotAssetsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var appIgnore = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/.gitignore", cancellationToken).ConfigureAwait(false);
        var appBot = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/shared/.bot/README.md", cancellationToken).ConfigureAwait(false);
        var libIgnore = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/shared/.gitignore", cancellationToken).ConfigureAwait(false);
        var libBot = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/shared/.bot/README.md", cancellationToken).ConfigureAwait(false);
        var appGuide = await source.ReadTextAsync("skills/dotnet-new-app-slnx/references/app.md", cancellationToken).ConfigureAwait(false);
        var libGuide = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/references/library.md", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("app shared .gitignore", appIgnore, "!.bot/README.md");
        RepoSourceReader.RequireContains("lib shared .gitignore", libIgnore, "!.bot/README.md");
        RepoSourceReader.RequireContains("lib shared .gitignore", libIgnore, "!/.docfx/packages/");
        RepoSourceReader.RequireContains("lib shared .gitignore", libIgnore, "!/.docfx/packages/**");
        RepoSourceReader.RequireContains("lib shared .gitignore", libIgnore, "/.docfx/wwwroot/");
        RepoSourceReader.RequireContains("app .bot README", appBot, "# .bot Workspace");
        RepoSourceReader.RequireContains("lib .bot README", libBot, "# .bot Workspace");
        RepoSourceReader.RequireContains("app shared copy guidance", appGuide, "manually restore the missing files directly from the repository source tree");
        RepoSourceReader.RequireContains("lib shared copy guidance", libGuide, "manually restore the missing files directly from the repository source tree");
    }

    private static async Task ValidateLibrarySkillAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var skill = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/SKILL.md", cancellationToken).ConfigureAwait(false);
        foreach (var needle in new[]
        {
            "current working directory",
            "{PROJECT_NAME}",
            "{DOCFX_TARGET_FRAMEWORK}",
            $"{cli} restore-missing-shared-assets --skill-root \"<skill-root>\"",
            $"{cli} validate-workflows --repo-root \"<repo-root>\"",
            "In PowerShell, prefer .NET file APIs",
            "If the host does not render native form controls, follow the deterministic plain-text fallback defined in `FORMS.md` instead of improvising your own questioning style.",
            "Consistency matters more than creativity during parameter collection.",
            "treat a blank response as accepting that shown value",
            "surface every other generally supported non-preview LTS and STS channel",
            "Additional single-target choices: every other supported LTS or STS channel",
            "Highest selected generally supported non-preview TFM used for DocFX metadata generation",
            "Highest selected generally supported non-preview executable TFM from `target_frameworks`",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-lib-slnx/SKILL.md", skill, needle);
        }
    }

    private static async Task ValidateLibraryFormsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var forms = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/FORMS.md", cancellationToken).ConfigureAwait(false);
        foreach (var needle in new[]
        {
            "### target_frameworks",
            "If native structured input widgets are unavailable, fall back to the deterministic plain-text interaction format described in the presentation rules below.",
            "If the user leaves this field blank after seeing that default, accept `{solution_name}` and continue instead of asking again.",
            "every other generally supported non-preview .NET LTS and STS channel",
            "Prefer the host's native structured input controls for every field when they are available.",
            "Start with `Field: <field-name>`",
            "compute quick-pick suggestions",
            "Include one additional single-target quick-pick for every other supported LTS or STS channel",
            "If a field with a `default` or `computed_default` is shown to the user and they leave it blank, treat that as accepting the presented recommended value.",
            "Expanded scope: all generally supported `.NET` channels",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-lib-slnx/FORMS.md", forms, needle);
        }
    }

    private static async Task ValidateLibraryReferenceGuideAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var guide = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/references/library.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireNotContains("dotnet-new-lib-slnx/references/library.md", guide, "{REPO_SLUG}/");
        foreach (var needle in new[]
        {
            "current working directory",
            "do not create an extra solution-named wrapper folder",
            "src/{PROJECT_NAME}/{PROJECT_NAME}.csproj",
            "Recommended PowerShell approach for rewritten templates:",
            "offer every other generally supported non-preview .NET LTS and STS channel",
            "highest selected generally supported non-preview executable TFM",
        })
        {
            RepoSourceReader.RequireContains("dotnet-new-lib-slnx/references/library.md", guide, needle);
        }
    }

    private static async Task ValidateLibraryTemplatesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var testProject = XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/test.csproj", cancellationToken).ConfigureAwait(false));
        var benchmarkProject = XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/benchmark.csproj", cancellationToken).ConfigureAwait(false));
        var nugetReadme = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/nuget-readme.md", cancellationToken).ConfigureAwait(false);
        var sharedReadme = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/shared/README.md", cancellationToken).ConfigureAwait(false);
        var agents = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md", cancellationToken).ConfigureAwait(false);
        var docfxRaw = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/.docfx/docfx.json", cancellationToken).ConfigureAwait(false);
        using var _ = JsonDocument.Parse(docfxRaw);
        var toc = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/.docfx/toc.yml", cancellationToken).ConfigureAwait(false);

        if (!ReadIncludeValues(testProject, "ProjectReference").Contains(@"..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj"))
        {
            throw new InvalidDataException(@"library test.csproj must reference ..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj.");
        }

        if (!ReadIncludeValues(benchmarkProject, "ProjectReference").Contains(@"..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj"))
        {
            throw new InvalidDataException(@"library benchmark.csproj must reference ..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj.");
        }

        RepoSourceReader.RequireContains("library nuget-readme.md", nugetReadme, "dotnet add package {PROJECT_NAME}");
        RepoSourceReader.RequireContains("library shared README", sharedReadme, "dotnet add package {PROJECT_NAME}");
        RepoSourceReader.RequireContains("library shared AGENTS.md", agents, "{PROJECT_NAME}.Tests");
        RepoSourceReader.RequireContains("library docfx.json", docfxRaw, "{PROJECT_NAME}/**.csproj");
        RepoSourceReader.RequireContains("library docfx.json", docfxRaw, "{DOCFX_TARGET_FRAMEWORK}");
        RepoSourceReader.RequireContains("library docfx.json", docfxRaw, "{COMPANY_OR_PERSON}");
        RepoSourceReader.RequireNotContains("library docfx.json", docfxRaw, "{COMPANY}");
        RepoSourceReader.RequireContains("library toc.yml", toc, "api/{PROJECT_NAME}.html");
    }

    private static async Task ValidateLibraryBenchmarkRunnerAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var runnerProject = XDocument.Parse(await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/benchmark-runner.csproj", cancellationToken).ConfigureAwait(false));
        var program = await source.ReadTextAsync("skills/dotnet-new-lib-slnx/assets/library/benchmark-program.cs", cancellationToken).ConfigureAwait(false);
        if (!ReadIncludeValues(runnerProject, "ProjectReference").Contains(@"..\..\tuning\**\*.csproj"))
        {
            throw new InvalidDataException(@"benchmark-runner.csproj must preserve ProjectReference ..\..\tuning\**\*.csproj.");
        }

        RepoSourceReader.RequireMatch("benchmark-program.cs", program, @"namespace\s+\{BENCHMARK_RUNNER_NAMESPACE\};");
    }

    private static async Task ValidateRenderedAppWorkerPlaceholdersAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        string[] files =
        [
            "skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props",
            "skills/dotnet-new-app-slnx/assets/shared/testenvironments.json",
            "skills/dotnet-new-app-slnx/assets/shared/README.md",
            "skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs",
            "skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs",
            "skills/dotnet-new-app-slnx/assets/app/test.csproj",
            "skills/dotnet-new-app-slnx/assets/shared/.github/workflows/pr.yml",
            "skills/dotnet-new-app-slnx/assets/shared/.github/workflows/verify.yml",
        ];
        var map = CreateAppPlaceholderMap("Worker", "net10.0");
        var renderedWorkflows = new List<(string FileName, string Content)>();
        foreach (var file in files)
        {
            var rendered = RepoSourceReader.ApplyReplacements(await source.ReadTextAsync(file, cancellationToken).ConfigureAwait(false), map);
            var allowed = file.EndsWith("Worker.cs", StringComparison.Ordinal) ? new[] { "{Time}" } : [];
            RepoSourceReader.RequireNoUnexpectedPlaceholders(file, rendered, allowed);
            if (file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                renderedWorkflows.Add((file, rendered));
            }
        }

        var workflowReport = WorkflowConventionsValidator.ValidateFiles(renderedWorkflows);
        if (!workflowReport.Passed)
        {
            throw new InvalidDataException("Rendered app workflow templates failed naming validation:\n" +
                string.Join('\n', workflowReport.Violations.Select(v => $"{v.File}:{v.Line}: [{v.Rule}] {v.Message}")));
        }
    }

    private static async Task ValidateRenderedAppWebPlaceholdersAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        (string Name, string AppType, string[] Files)[] variants =
        [
            ("Empty Web", "Web", [
                "skills/dotnet-new-app-slnx/assets/app/web.csproj",
                "skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs",
                "skills/dotnet-new-app-slnx/assets/app/web/Program.startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/web/Startup.cs",
            ]),
            ("Web API", "Api", [
                "skills/dotnet-new-app-slnx/assets/app/web-api.csproj",
                "skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-api/Program.startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-api/Startup.cs",
            ]),
            ("MVC", "Mvc", [
                "skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.minimal.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Shared/_Layout.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewImports.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewStart.cshtml",
            ]),
            ("Web App / Razor", "WebApp", [
                "skills/dotnet-new-app-slnx/assets/app/webapp.csproj",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Program.minimal.cs",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Program.startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Startup.cs",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml.cs",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Shared/_Layout.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewImports.cshtml",
                "skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewStart.cshtml",
            ]),
        ];

        foreach (var (name, appType, files) in variants)
        {
            var map = CreateAppPlaceholderMap(appType, "net10.0");
            foreach (var file in files)
            {
                var rendered = RepoSourceReader.ApplyReplacements(await source.ReadTextAsync(file, cancellationToken).ConfigureAwait(false), map);
                RepoSourceReader.RequireNoUnexpectedPlaceholders($"{name}: {file}", rendered);
            }
        }
    }

    private static async Task ValidateRenderedAppSmokeBuildsAsync(RepoSourceReader source, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var workspaceRoot = Directory.CreateTempSubdirectory("agentic-app-smoke-");
        var cliHome = Directory.CreateTempSubdirectory("agentic-smoke-dotnet-home-");
        try
        {
            var sharedAssetFiles = await source.ListFilesAsync("skills/dotnet-new-app-slnx/assets/shared", cancellationToken).ConfigureAwait(false);
            var sharedContents = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var relative in sharedAssetFiles)
            {
                sharedContents[relative] = await source.ReadTextAsync($"skills/dotnet-new-app-slnx/assets/shared/{relative}", cancellationToken).ConfigureAwait(false);
            }

            var appBuildProps = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/Directory.Build.props", cancellationToken).ConfigureAwait(false);
            var appTestCsproj = await source.ReadTextAsync("skills/dotnet-new-app-slnx/assets/app/test.csproj", cancellationToken).ConfigureAwait(false);

            SmokeBuildCase[] cases =
            [
                new("ConsoleMinimal-net10", "Console", "net10.0", "skills/dotnet-new-app-slnx/assets/app/console.csproj", "skills/dotnet-new-app-slnx/assets/app/console/Program.minimal.cs", []),
                new("ConsoleStartup-net10", "Console", "net10.0", "skills/dotnet-new-app-slnx/assets/app/console.csproj", "skills/dotnet-new-app-slnx/assets/app/console/Program.startup.cs", [("skills/dotnet-new-app-slnx/assets/app/console/Startup.cs", "Startup.cs")]),
                new("WorkerMinimal-net10", "Worker", "net10.0", "skills/dotnet-new-app-slnx/assets/app/worker.csproj", "skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs", [("skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs", "Worker.cs")]),
                new("WebMinimal-net10", "Web", "net10.0", "skills/dotnet-new-app-slnx/assets/app/web.csproj", "skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs", []),
                new("WebApiMinimal-net11", "Api", "net11.0", "skills/dotnet-new-app-slnx/assets/app/web-api.csproj", "skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs", []),
                new("MvcStartup-net10", "Mvc", "net10.0", "skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj", "skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.startup.cs", [
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Startup.cs", "Startup.cs"),
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs", "Controllers/HomeController.cs"),
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml", "Views/Home/Index.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Shared/_Layout.cshtml", "Views/Shared/_Layout.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewImports.cshtml", "Views/_ViewImports.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewStart.cshtml", "Views/_ViewStart.cshtml"),
                ]),
                new("WebAppMinimal-net10", "WebApp", "net10.0", "skills/dotnet-new-app-slnx/assets/app/webapp.csproj", "skills/dotnet-new-app-slnx/assets/app/webapp/Program.minimal.cs", [
                    ("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml", "Pages/Index.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml.cs", "Pages/Index.cshtml.cs"),
                    ("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Shared/_Layout.cshtml", "Pages/Shared/_Layout.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewImports.cshtml", "Pages/_ViewImports.cshtml"),
                    ("skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewStart.cshtml", "Pages/_ViewStart.cshtml"),
                ]),
                new("WebApiMinimal-net10", "Api", "net10.0", "skills/dotnet-new-app-slnx/assets/app/web-api.csproj", "skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs", []),
            ];

            var requests = new List<(string CaseName, string CaseRoot, string[] ProjectPaths)>(cases.Length);
            var utf8NoBom = new UTF8Encoding(false);
            foreach (var item in cases)
            {
                var caseRoot = Path.Combine(workspaceRoot.FullName, item.Name);
                var map = CreateAppPlaceholderMap(item.AppType, item.TargetFramework);
                var projectDirectory = Path.Combine(caseRoot, "src", $"Acme.{item.AppType}");
                var projectPath = Path.Combine(projectDirectory, $"Acme.{item.AppType}.csproj");
                var testDirectory = Path.Combine(caseRoot, "test", $"Acme.{item.AppType}.FunctionalTests");
                var testProjectPath = Path.Combine(testDirectory, $"Acme.{item.AppType}.FunctionalTests.csproj");

                foreach (var (relative, content) in sharedContents)
                {
                    WriteRenderedFile(Path.Combine(caseRoot, relative), RepoSourceReader.ApplyReplacements(content, map), utf8NoBom);
                }

                WriteRenderedFile(Path.Combine(caseRoot, "Directory.Build.props"), RepoSourceReader.ApplyReplacements(appBuildProps, map), utf8NoBom);
                WriteRenderedFile(projectPath, RepoSourceReader.ApplyReplacements(await source.ReadTextAsync(item.Csproj, cancellationToken).ConfigureAwait(false), map), utf8NoBom);
                WriteRenderedFile(Path.Combine(projectDirectory, "Program.cs"), RepoSourceReader.ApplyReplacements(await source.ReadTextAsync(item.Program, cancellationToken).ConfigureAwait(false), map), utf8NoBom);
                WriteRenderedFile(testProjectPath, RepoSourceReader.ApplyReplacements(appTestCsproj, map), utf8NoBom);

                foreach (var (extraSource, extraDestination) in item.ExtraFiles)
                {
                    var extraContent = await source.ReadTextAsync(extraSource, cancellationToken).ConfigureAwait(false);
                    WriteRenderedFile(Path.Combine(projectDirectory, extraDestination), RepoSourceReader.ApplyReplacements(extraContent, map), utf8NoBom);
                }

                requests.Add((item.Name, caseRoot, [projectPath, testProjectPath]));
            }

            var environment = RepositoryValidation.CreateIsolatedDotNetEnvironment(cliHome.FullName);
            var failures = new ConcurrentQueue<string>();
            var gate = new Lock();
            var parallelism = Math.Max(1, Math.Min(requests.Count, Math.Min(4, Environment.ProcessorCount)));
            diagnostics.WriteLine($"[RUN] app smoke builds: {requests.Count} work item(s), {parallelism} worker(s)");

            await Parallel.ForEachAsync(requests, new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken,
            }, async (request, ct) =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outputs = new List<string>(request.ProjectPaths.Length);
                var failed = false;
                foreach (var projectPath in request.ProjectPaths)
                {
                    var lines = new StringBuilder();
                    var lineGate = new Lock();
                    var outcome = await ChildProcess.RunAsync(
                        new ChildProcessRequest("dotnet", ["build", projectPath, "--nologo", "-m:1", "-nodeReuse:false"],
                            request.CaseRoot, Environment: environment, Timeout: TimeSpan.FromMinutes(4)),
                        (line, _) =>
                        {
                            lock (lineGate)
                            {
                                lines.AppendLine(line);
                            }
                        }, onStarted: null, ct).ConfigureAwait(false);
                    if (outcome.TimedOut || outcome.ExitCode != 0)
                    {
                        failed = true;
                    }

                    outputs.Add($"[{projectPath}]\n{lines.ToString().TrimEnd()}");
                }

                clock.Stop();
                lock (gate)
                {
                    diagnostics.WriteLine($"[{(failed ? "FAIL" : "PASS")}] app smoke build {request.CaseName} ({clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s)");
                }

                if (failed)
                {
                    failures.Enqueue($"[{request.CaseName}] dotnet build failed for {string.Join(", ", request.ProjectPaths)}\n{string.Join("\n\n", outputs)}");
                }
            }).ConfigureAwait(false);

            if (!failures.IsEmpty)
            {
                throw new InvalidDataException(string.Join("\n\n", failures));
            }
        }
        finally
        {
            DeleteQuietly(workspaceRoot);
            DeleteQuietly(cliHome);
        }
    }

    private static async Task ValidateRenderedLibraryPlaceholdersAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        string[] files =
        [
            "skills/dotnet-new-lib-slnx/assets/library/test.csproj",
            "skills/dotnet-new-lib-slnx/assets/library/benchmark.csproj",
            "skills/dotnet-new-lib-slnx/assets/library/nuget-readme.md",
            "skills/dotnet-new-lib-slnx/assets/shared/README.md",
            "skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md",
            "skills/dotnet-new-lib-slnx/assets/library/.docfx/docfx.json",
            "skills/dotnet-new-lib-slnx/assets/library/.docfx/toc.yml",
            "skills/dotnet-new-lib-slnx/assets/library/.docfx/BuildDocfxImage.ps1",
            "skills/dotnet-new-lib-slnx/assets/library/.docfx/PublishDocfxImage.ps1",
            "skills/dotnet-new-lib-slnx/assets/library/benchmark-program.cs",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/assurance.yml",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/deploy.yml",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/pr.yml",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/prerelease.yml",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/release.yml",
            "skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/verify.yml",
        ];
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{SOLUTION_NAME}"] = "MyLibrary",
            ["{ROOT_NAMESPACE}"] = "Acme",
            ["{PROJECT_NAME}"] = "MyLibrary",
            ["{AUTHOR}"] = "Jane Doe",
            ["{AUTHOR_EMAIL}"] = "jane@example.com",
            ["{COMPANY_OR_PERSON}"] = "Jane Doe",
            ["{COPYRIGHT_YEAR}"] = "2026",
            ["{PACKAGE_PROJECT_URL}"] = "https://example.com/mylibrary",
            ["{REPOSITORY_URL}"] = "https://github.com/acme/mylibrary",
            ["{REPO_OWNER}"] = "acme",
            ["{REPO_SLUG}"] = "mylibrary",
            ["{TARGET_FRAMEWORKS}"] = "net11.0;net10.0",
            ["{EXECUTABLE_TARGET_FRAMEWORKS}"] = "net11.0;net10.0",
            ["{DOCFX_TARGET_FRAMEWORK}"] = "net10.0",
            ["{BENCHMARK_RUNNER_PROJECT_NAME}"] = "benchmark-runner",
            ["{BENCHMARK_RUNNER_NAMESPACE}"] = "benchmark_runner",
            ["{BENCHMARK_RUNNER_TARGET_FRAMEWORK}"] = "net10.0",
            ["{BENCHMARK_RUNTIME_JOBS}"] = "                    .AddJob(slimJob.WithRuntime(CoreRuntime.Core10_0))",
            ["{SNK_FILE}"] = "mylibrary.snk",
            ["{SONARCLOUD_ORG}"] = "acme",
            ["{SONARCLOUD_KEY}"] = "acme_mylibrary",
        };

        var renderedWorkflows = new List<(string FileName, string Content)>();
        foreach (var file in files)
        {
            var rendered = RepoSourceReader.ApplyReplacements(await source.ReadTextAsync(file, cancellationToken).ConfigureAwait(false), map);
            string[] allowed = file switch
            {
                "skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md" => ["{TOptions}"],
                "skills/dotnet-new-lib-slnx/assets/library/.docfx/BuildDocfxImage.ps1" => ["{container}"],
                _ when file.Contains("/.github/workflows/", StringComparison.Ordinal) => ["{0}", "{1}", "{40}", "{commit}"],
                _ => [],
            };
            RepoSourceReader.RequireNoUnexpectedPlaceholders(file, rendered, allowed);
            if (file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) && file.Contains("/.github/workflows/", StringComparison.Ordinal))
            {
                renderedWorkflows.Add((file, rendered));
            }
        }

        var workflowReport = WorkflowConventionsValidator.ValidateFiles(renderedWorkflows);
        if (!workflowReport.Passed)
        {
            throw new InvalidDataException("Rendered library workflow templates failed naming validation:\n" +
                string.Join('\n', workflowReport.Violations.Select(v => $"{v.File}:{v.Line}: [{v.Rule}] {v.Message}")));
        }

        var prWorkflow = renderedWorkflows.Single(w => w.FileName.EndsWith("/pr.yml", StringComparison.Ordinal)).Content;
        var releaseWorkflow = renderedWorkflows.Single(w => w.FileName.EndsWith("/release.yml", StringComparison.Ordinal)).Content;
        RepoSourceReader.RequireContains("rendered lib pr.yml", prWorkflow, "codebeltnet/install-dotnet@v3");
        RepoSourceReader.RequireContains("rendered lib pr.yml", prWorkflow, "codebeltnet/docfx-oci-build@v1");
        RepoSourceReader.RequireContains("rendered lib release.yml", releaseWorkflow, "codebeltnet/install-dotnet@v3");
        RepoSourceReader.RequireContains("rendered lib release.yml", releaseWorkflow, "sign-assembly: 'true'");
        RepoSourceReader.RequireContains("rendered lib release.yml", releaseWorkflow, "skip-sign-assembly: 'false'");
        RepoSourceReader.RequireContains("rendered lib release.yml", releaseWorkflow, "signing-key-path: 'mylibrary.snk'");
    }

    private static Dictionary<string, string> CreateAppPlaceholderMap(string appType, string targetFramework)
    {
        var match = TargetMajorPattern().Match(targetFramework);
        if (!match.Success)
        {
            throw new InvalidDataException($"Unsupported TargetFramework for test map: {targetFramework}");
        }

        var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var aspNetVersion = major switch
        {
            11 => "11.0.0",
            10 => "10.0.5",
            _ => throw new InvalidDataException($"No test fixture version configured for TFM major {major}"),
        };

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{SOLUTION_NAME}"] = "DemoApp",
            ["{ROOT_NAMESPACE}"] = "Acme",
            ["{REPO_SLUG}"] = "demoapp",
            ["{TARGET_FRAMEWORK}"] = targetFramework,
            ["{AppType}"] = appType,
            ["{UBUNTU_TESTRUNNER_TAG}"] = $"codebeltnet/ubuntu-testrunner:{major}",
            ["{CODEBELT_EXTENSIONS_XUNIT_APP_VERSION}"] = "12.0.1",
            ["{MICROSOFT_NET_TEST_SDK_VERSION}"] = "18.3.0",
            ["{MINVER_VERSION}"] = "7.0.0",
            ["{CODEBELT_COVERLET_MTP_VERSION}"] = "10.1.0",
            ["{MICROSOFT_TESTING_EXTENSIONS_HANGDUMP_VERSION}"] = "2.4.1",
            ["{XUNIT_V3_VERSION}"] = "4.0.1",
            ["{XUNIT_V3_RUNNER_CONSOLE_VERSION}"] = "4.0.1",
            ["{XUNIT_RUNNER_VISUALSTUDIO_VERSION}"] = "4.0.0",
            ["{CODEBELT_BOOTSTRAPPER_CONSOLE_VERSION}"] = "5.0.5",
            ["{CODEBELT_BOOTSTRAPPER_WEB_VERSION}"] = "5.0.5",
            ["{CODEBELT_BOOTSTRAPPER_WORKER_VERSION}"] = "5.0.5",
            ["{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}"] = aspNetVersion,
            ["{MICROSOFT_ASPNETCORE_MVC_RAZOR_RUNTIMECOMPILATION_VERSION}"] = aspNetVersion,
            ["{MICROSOFT_EXTENSIONS_HOSTING_VERSION}"] = "10.0.5",
        };
    }

    private static HashSet<string> ReadIncludeValues(XDocument document, string elementName) =>
        document.Descendants(elementName)
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToHashSet(StringComparer.Ordinal);

    private static string[] ReadManifestFiles(JsonElement root) =>
        root.GetProperty("files").EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static void WriteRenderedFile(string destination, string content, Encoding encoding)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, content, encoding);
    }

    private static void DeleteQuietly(DirectoryInfo directory)
    {
        try
        {
            if (directory.Exists)
            {
                directory.Delete(recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^net(\d+)\.0$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetMajorPattern();

    [GeneratedRegex(@"^(?:---\s*$|applyTo\s*:|description\s*:)", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex VendorFrontmatterPattern();

    [GeneratedRegex(@"^#{1,6} .+$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^```[^\r\n]*\r?\n(?<code>.*?)^```\s*$", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FencedCodeBlockPattern();

    [GeneratedRegex(@"copilot-instructions\.md|Copilot instructions|^\s*applyTo\s*:", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex VendorLeakagePattern();

    private sealed record SmokeBuildCase(string Name, string AppType, string TargetFramework, string Csproj, string Program, (string Source, string Destination)[] ExtraFiles);
}
