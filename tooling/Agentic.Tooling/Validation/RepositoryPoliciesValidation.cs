using System.Text.RegularExpressions;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Governance and safety policy checks: local shell execution rules and model-free CI and deterministic checks.
/// </summary>
internal static partial class RepositoryPoliciesValidation
{
    private static readonly string LegacyShell = "power" + "shell";
    private static readonly HashSet<string> ShellScanExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".json", ".md", ".ps1", ".yml", ".yaml",
    };

    private static readonly (Regex Pattern, string Message)[] LegacyShellRules =
    [
        (new Regex($@"\b{Regex.Escape(LegacyShell)}(?:\.exe)?\s+-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "Local command examples must use `pwsh` 7+ instead of the legacy executable."),
        (new Regex($@"\bshell:\s*{Regex.Escape(LegacyShell)}(?:\.exe)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "Workflow steps that explicitly choose a `pwsh`-style shell must use `pwsh`."),
    ];

    private static readonly HashSet<string> AutomationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ps1", ".psm1", ".py", ".sh", ".yml", ".yaml",
    };

    private static readonly Regex[] AiCliLaunchPatterns =
    [
        new(@"\bopencode(?:\.exe|\.cmd)?\s+run\b|\beval-runner(?:\.dll|\.exe)?[""']?\s+(?:fanout|execute)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bGet-Command\s+(?:copilot|claude|codex|gemini)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant),
        new(@"(?:^|[;&|]\s*|&\s*|Start-Process\s+)(?:copilot|claude|codex|gemini)(?:\.exe|\.cmd|\.ps1)?\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant),
        new(@"\b(?:copilot|claude|gemini)(?:\.exe|\.cmd|\.ps1)?\b[^\r\n]{0,120}\s(?:-p|--print)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant),
        new(@"\bcodex(?:\.exe|\.cmd|\.ps1)?\s+exec\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant),
    ];

    public static bool IsLocalShellScanCandidate(string relativePath)
    {
        var normalized = RepoSourceReader.NormalizeRelativePath(relativePath);
        if (normalized is "CHANGELOG.md")
        {
            return false;
        }

        // Exclude this scanner's own test vectors.
        if (normalized == "tooling/Agentic.Tooling/Validation/RepositoryPoliciesValidation.cs")
        {
            return false;
        }

        return ShellScanExtensions.Contains(Path.GetExtension(normalized));
    }

    public static IReadOnlyList<ShellPolicyFinding> ScanLocalShellPolicy(IEnumerable<(string Path, string Content)> items)
    {
        var findings = new List<ShellPolicyFinding>();
        foreach (var (rawPath, content) in items)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var path = RepoSourceReader.NormalizeRelativePath(rawPath);
            if (!IsLocalShellScanCandidate(path))
            {
                continue;
            }

            var lines = (content ?? string.Empty).ReplaceLineEndings("\n").Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                foreach (var (pattern, message) in LegacyShellRules)
                {
                    if (pattern.IsMatch(line))
                    {
                        findings.Add(new ShellPolicyFinding(path, index + 1, line, message));
                        break;
                    }
                }
            }
        }

        return findings;
    }

    public static async Task ValidateLocalShellGuidanceAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var items = new List<(string Path, string Content)>();
        foreach (var path in await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!IsLocalShellScanCandidate(path))
            {
                continue;
            }

            if (source.IsWorkingTree && !await source.ExistsAsync(path, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            items.Add((path, await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false)));
        }

        var findings = ScanLocalShellPolicy(items);
        if (findings.Count > 0)
        {
            var details = findings.Select(f => $"{f.Path}:{f.LineNumber}: {f.Message}\n       {f.Line.Trim()}");
            throw new InvalidDataException("Legacy `powershell` executable usage is still present; update these lines:\n" + string.Join('\n', details));
        }
    }

    public static void ValidateLocalShellScannerSelfTests()
    {
        var legacyExe = LegacyShell + ".exe";
        var fence = new string('`', 3);
        (string Name, string Path, string Content, bool ExpectViolation)[] cases =
        [
            ("maintained skill legacy command", "skills/example/case-01.md", $"{LegacyShell} -NoProfile -File ./scripts/example.ps1", true),
            ("case-variant legacy command", "skills/example/case-02.md", "PoWeR" + "ShElL -NoProfile -File ./scripts/example.ps1", true),
            ("legacy executable command", "skills/example/case-03.md", $"{legacyExe} -Command Get-ChildItem", true),
            ("pwsh script command", "skills/example/case-04.md", "pwsh -NoProfile -File ./scripts/example.ps1", false),
            ("bash command", "skills/example/case-05.md", "bash ./scripts/example.sh", false),
            ("workflow bash shell", ".github/workflows/case-06.yml", "shell: bash", false),
            ("workflow pwsh shell", ".github/workflows/case-07.yml", "shell: pwsh", false),
            ("powershell fence", "skills/example/case-08.md", $"{fence}powershell\n$value = 1\n{fence}", false),
            ("PowerShell session prose", "skills/example/case-09.md", "Use a PowerShell session if that is the host the user already chose.", false),
            ("released changelog exclusion", "CHANGELOG.md", $"{LegacyShell} -File ./scripts/example.ps1", false),
            ("legacy workflow shell", ".github/workflows/case-11.yml", $"shell: {LegacyShell}", true),
        ];

        var findings = ScanLocalShellPolicy(cases.Select(c => (c.Path, c.Content)));
        foreach (var item in cases)
        {
            var matched = findings.Where(f => f.Path == item.Path).ToArray();
            if (item.ExpectViolation && matched.Length == 0)
            {
                throw new InvalidDataException($"Expected a finding for '{item.Name}' but none was reported.");
            }

            if (!item.ExpectViolation && matched.Length > 0)
            {
                throw new InvalidDataException($"Expected no finding for '{item.Name}' but found: {matched[0].Message}");
            }
        }
    }

    public static async Task ValidateLocalShellDocsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var agents = await source.ReadTextAsync("AGENTS.md", cancellationToken).ConfigureAwait(false);
        var contributing = await source.ReadTextAsync("CONTRIBUTING.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("AGENTS.md", agents, "## Local Shell Execution");
        RepoSourceReader.RequireContains("AGENTS.md", agents, "Agents may use any appropriate local shell.");
        RepoSourceReader.RequireContains("AGENTS.md", agents, "use PowerShell 7+ through `pwsh`; never invoke `powershell` or `powershell.exe`");
        RepoSourceReader.RequireContains("CONTRIBUTING.md", contributing, "dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite Templates");
        RepoSourceReader.RequireContains("CONTRIBUTING.md", contributing, "dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite Templates --ref HEAD");
    }

    private static readonly Regex ScriptReference = new(
        @"(?<![\w/.<>-])(?:\./)?((?:[\w.-]+/)*scripts/[\w./-]+\.(?:ps1|psm1|py|cjs|mjs|sh))\b",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Finds script paths that maintained Markdown names but that do not exist, relative to the repository root or, for a
    /// document inside <c>skills/&lt;name&gt;/</c>, to that skill. The changelog keeps history and eval fixtures keep the
    /// consumer repositories they describe, so neither is scanned.
    /// </summary>
    public static IReadOnlyList<string> FindMissingScriptReferences(IEnumerable<(string Path, string Content)> documents, Func<string, bool> exists)
    {
        var findings = new List<string>();
        foreach (var (path, content) in documents)
        {
            if (!IsScriptReferenceScanCandidate(path))
            {
                continue;
            }

            var parts = path.Split('/');
            var skillRoot = parts is ["skills", var skill, ..] ? $"skills/{skill}/" : null;
            foreach (var reference in ScriptReference.Matches(content).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal))
            {
                // A parent segment could leave the repository, and the result would tell a pull request author whether
                // that path exists on the runner, so it is reported without asking the file system.
                if (reference.Split('/').Contains("..", StringComparer.Ordinal))
                {
                    findings.Add($"{path}: {reference} (parent segments are not allowed)");
                    continue;
                }

                if (!exists(reference) && (skillRoot is null || !exists(skillRoot + reference)))
                {
                    findings.Add($"{path}: {reference}");
                }
            }
        }

        return findings;
    }

    private static bool IsScriptReferenceScanCandidate(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
        path != "CHANGELOG.md" &&
        !path.Contains("/evals/", StringComparison.Ordinal);

    public static async Task ValidateScriptReferencesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var tracked = (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var documents = new List<(string, string)>();
        foreach (var path in tracked.Where(IsScriptReferenceScanCandidate).Order(StringComparer.Ordinal))
        {
            documents.Add((path, await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false)));
        }

        Func<string, bool> exists = source.IsWorkingTree
            ? reference => File.Exists(Path.Combine(source.RepositoryRoot, reference))
            : tracked.Contains;
        var missing = FindMissingScriptReferences(documents, exists);
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"Documentation names scripts that do not exist: {string.Join("; ", missing)}");
        }
    }

    /// <summary>
    /// Returns every reference to the skills' .NET tool that either hardcodes a concrete package version
    /// (<c>Codebelt.Agentic.Cli@&lt;digit&gt;...</c>) or invokes <c>dnx Codebelt.Agentic.Cli</c> in any form other than
    /// <c>dnx Codebelt.Agentic.Cli --yes -- </c>. The <c>--</c> separator keeps capability options such as
    /// <c>--version</c> or <c>--source</c> from being taken by <c>dnx</c> itself, and the <c>dnx</c> command, unlike
    /// <c>dotnet dnx</c>, is not stopped by a consumer <c>global.json</c> that pins an SDK older than 10 (from the
    /// 10.0.400 SDK on, it selects the newest installed SDK). C# sources compose the command themselves and must not
    /// hardcode <c>Codebelt.Agentic.Cli@&lt;version&gt;</c>. Abstract placeholders such as <c>@&lt;version&gt;</c> in
    /// repository documentation outside <c>skills/</c> are allowed.
    /// </summary>
    public static IReadOnlyList<string> FindMisalignedToolReferences(IEnumerable<(string Path, string Content)> documents)
    {
        const string package = Packaging.AgenticCliVersion.PackageId;
        const string expected = $"{Packaging.AgenticCliVersion.CommandPrefix} ";
        var misaligned = new List<string>();
        foreach (var (path, content) in documents)
        {
            var code = path.EndsWith(".cs", StringComparison.Ordinal);
            var inSkills = path.StartsWith("skills/", StringComparison.Ordinal);
            for (var index = content.IndexOf(package, StringComparison.Ordinal); index >= 0; index = content.IndexOf(package, index + package.Length, StringComparison.Ordinal))
            {
                var after = index + package.Length;
                if (after < content.Length && content[after] == '@')
                {
                    var versionStart = after + 1;
                    var hasConcreteVersion = versionStart < content.Length && char.IsAsciiDigit(content[versionStart]);
                    if (hasConcreteVersion || inSkills)
                    {
                        var line = content.AsSpan(0, index).Count('\n') + 1;
                        misaligned.Add($"{path}:{line}");
                    }

                    continue;
                }

                if (code)
                {
                    continue;
                }

                var dnxStart = index - "dnx ".Length;
                if (dnxStart < 0 || string.CompareOrdinal(content, dnxStart, "dnx ", 0, "dnx ".Length) != 0)
                {
                    continue;
                }

                var aligned = string.CompareOrdinal(content, dnxStart, expected, 0, expected.Length) == 0
                    && !content.AsSpan(0, dnxStart).EndsWith("dotnet ", StringComparison.Ordinal);
                if (!aligned)
                {
                    var line = content.AsSpan(0, index).Count('\n') + 1;
                    misaligned.Add($"{path}:{line}");
                }
            }
        }

        return misaligned;
    }

    /// <summary>
    /// Returns the files that break the launcher contract of a skill that runs the CLI tool: its <c>SKILL.md</c> must hold
    /// <see cref="Packaging.AgenticCliVersion.LauncherPointer"/> exactly once and no inline copy of the guidance, and its
    /// <see cref="Packaging.AgenticCliVersion.LauncherReferencePath"/> must equal <see cref="Packaging.AgenticCliVersion.LauncherReference"/>.
    /// </summary>
    public static IEnumerable<string> FindMissingLauncherGuidance(IEnumerable<(string Path, string Content)> documents)
    {
        foreach (var skill in documents.Where(d => d.Path.StartsWith("skills/", StringComparison.Ordinal))
                     .GroupBy(d => d.Path.Split('/')[1]))
        {
            if (!UsesAgenticCli(skill)) continue;
            var path = $"skills/{skill.Key}/SKILL.md";
            var entry = skill.FirstOrDefault(d => d.Path == path).Content;
            if (entry is null
                || entry.Split('\n').Count(line => line.TrimEnd() == Packaging.AgenticCliVersion.LauncherPointer) != 1
                || entry.Contains(Packaging.AgenticCliVersion.LauncherGuidance, StringComparison.Ordinal))
                yield return path;
            var referencePath = $"skills/{skill.Key}/{Packaging.AgenticCliVersion.LauncherReferencePath}";
            var reference = skill.FirstOrDefault(d => d.Path == referencePath).Content;
            if (reference?.ReplaceLineEndings("\n") != Packaging.AgenticCliVersion.LauncherReference)
                yield return referencePath;
        }
    }

    /// <summary>
    /// Writes <see cref="Packaging.AgenticCliVersion.LauncherReference"/> to every skill under <paramref name="repositoryRoot"/>
    /// that runs the CLI tool, so the single source in <see cref="Packaging.AgenticCliVersion"/> reaches each installable skill.
    /// Returns the skill-relative files it changed.
    /// </summary>
    public static IReadOnlyList<string> StampLauncherGuidance(string repositoryRoot)
    {
        var changed = new List<string>();
        foreach (var skill in Directory.EnumerateDirectories(Path.Combine(repositoryRoot, "skills")).Order(StringComparer.Ordinal))
        {
            var documents = Directory.EnumerateFiles(skill, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/'))
                .Where(file => Packaging.AgenticCliVersion.IsSkillDocument(file) && !file.Contains("/bin/", StringComparison.Ordinal) && !file.Contains("/obj/", StringComparison.Ordinal))
                .Select(file => (file, File.ReadAllText(Path.Combine(repositoryRoot, file))));
            if (!UsesAgenticCli(documents)) continue;
            var target = Path.Combine(skill, Packaging.AgenticCliVersion.LauncherReferencePath);
            if (File.Exists(target) && File.ReadAllText(target).ReplaceLineEndings("\n") == Packaging.AgenticCliVersion.LauncherReference) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, Packaging.AgenticCliVersion.LauncherReference);
            changed.Add(Path.GetRelativePath(repositoryRoot, target).Replace('\\', '/'));
        }

        return changed;
    }

    private static bool UsesAgenticCli(IEnumerable<(string Path, string Content)> skill) =>
        skill.Any(d => !d.Path.EndsWith("/" + Packaging.AgenticCliVersion.LauncherReferencePath, StringComparison.Ordinal)
            && d.Content.Contains(Packaging.AgenticCliVersion.CommandPrefix, StringComparison.Ordinal));

    public static async Task ValidateAgenticCliReferencesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var documents = new List<(string, string)>();
        foreach (var path in (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false))
            .Where(path => path is "README.md" or "AGENTS.md" or "CONTRIBUTING.md" || Packaging.AgenticCliVersion.IsSkillDocument(path)))
        {
            documents.Add((path, await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false)));
        }

        var misaligned = FindMisalignedToolReferences(documents);
        var missing = FindMissingLauncherGuidance(documents).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"Point SKILL.md to {Packaging.AgenticCliVersion.LauncherReferencePath} exactly once with AgenticCliVersion.LauncherPointer, without an inline copy, and run 'agentic-tooling stamp-launcher-guidance' to refresh the reference: {string.Join(", ", missing)}");
        if (misaligned.Count > 0)
        {
            throw new InvalidDataException($"Skill tool references must read '{Packaging.AgenticCliVersion.CommandPrefix} <capability>' without hardcoded version pins (C#: \"{Packaging.AgenticCliVersion.PackageId}\"): {string.Join(", ", misaligned)}");
        }
    }

    /// <summary>
    /// Returns the file-based apps (a <c>.cs</c> file that declares <c>#:property TargetFramework=</c>) that do not also
    /// declare <c>#:property RollForward=Major</c>, so a machine with only a newer major runtime can still run them.
    /// </summary>
    public static IReadOnlyList<string> FindAppsWithoutMajorRollForward(IEnumerable<(string Path, string Content)> sources) =>
        [.. sources
            .Where(source => source.Path.EndsWith(".cs", StringComparison.Ordinal)
                && source.Content.Contains("#:property TargetFramework=", StringComparison.Ordinal)
                && !source.Content.Contains("#:property RollForward=Major", StringComparison.Ordinal))
            .Select(source => source.Path)];

    public static async Task ValidateFileBasedAppRollForwardAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var apps = new List<(string, string)>();
        // Apps sit directly in a scripts directory; eval fixtures are free to be defective and are not checked.
        foreach (var path in (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(path => FileBasedAppLocation().IsMatch(path)))
        {
            apps.Add((path, await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false)));
        }

        var missing = FindAppsWithoutMajorRollForward(apps);
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"File-based apps must declare '#:property RollForward=Major': {string.Join(", ", missing)}");
        }
    }

    [GeneratedRegex(@"^(?:tooling/eval-runners/|test/regression-drivers/|skills/[^/]+/scripts/)[^/]+\.cs$", RegexOptions.CultureInvariant)]
    private static partial Regex FileBasedAppLocation();

    public static bool MatchesAiCliLaunch(string content) => AiCliLaunchPatterns.Any(pattern => pattern.IsMatch(content));

    public static async Task ValidateModelFreeAutomationAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var candidatePaths = (await source.ListWorktreeOrTrackedSubtreesAsync(["tooling", "test/regression-drivers", ".github"], cancellationToken).ConfigureAwait(false))
            // Repository automation scripts: the regression drivers, the scripts directly under tooling/ and the workflows.
            .Where(path => (path.StartsWith("test/regression-drivers/", StringComparison.Ordinal) || path.StartsWith(".github/", StringComparison.Ordinal) ||
                    (path.StartsWith("tooling/", StringComparison.Ordinal) && path.Count(c => c == '/') == 1)) &&
                AutomationExtensions.Contains(Path.GetExtension(path)))
            .ToArray();

        var launchFindings = new List<string>();
        foreach (var path in candidatePaths)
        {
            var content = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (MatchesAiCliLaunch(content))
            {
                launchFindings.Add(path);
            }
        }

        if (launchFindings.Count > 0)
        {
            throw new InvalidDataException($"Routine validation and CI must not launch AI/LLM CLIs: {string.Join(", ", launchFindings.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}");
        }
    }

    internal sealed record ShellPolicyFinding(string Path, int LineNumber, string Line, string Message);
}
