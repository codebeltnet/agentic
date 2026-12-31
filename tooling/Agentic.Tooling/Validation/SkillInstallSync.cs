using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Packaging;

namespace Agentic.Tooling.Validation;

internal static partial class SkillInstallSync
{
    private static readonly StringComparer FileNameComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static async Task<int> RunAsync(string repositoryRoot, string profileRoot, IReadOnlyList<string> requested,
        bool verifyOnly, bool prune, TextWriter output, CancellationToken cancellationToken, ProgressWriter? progress = null,
        ContributorPackageOptions? package = null)
    {
        progress ??= new ProgressWriter(output, "sync-skill-install", quiet: false, heartbeats: true,
            ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(verifyOnly ? "verifying local skill installs" : "syncing local skill installs");
        using var heartbeatStop = new CancellationTokenSource();
        var activity = "checking local skill files";
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => activity, heartbeatStop.Token);

        try
        {
            var skillsRoot = Path.Combine(repositoryRoot, "skills");
            var skills = requested.Count == 0
                ? Directory.GetDirectories(skillsRoot).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray()
                : requested.SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
            var invalid = Array.Find(skills, name => !SkillName().IsMatch(name));
            if (skills.Length == 0 || invalid is not null)
            {
                progress.Failed(skills.Length == 0 ? "Specify at least one skill name." : $"Invalid skill name '{invalid}'. Expected a kebab-case directory name.");
                return 1;
            }

            var hosts = new[] { Path.Combine(profileRoot, ".claude"), Path.Combine(profileRoot, ".agents"), Path.Combine(profileRoot, ".gemini", "antigravity-cli") };
            var activeHosts = hosts.Where(Directory.Exists).ToArray();
            if (activeHosts.Length == 0)
            {
                progress.Failed("Install sync: no recognized local host installation roots found.");
                return 1;
            }

            // Installed skills are only as usable as the tool they run: make this checkout's implementation runnable before
            // any skill file changes, and leave every installation untouched when that fails. The lock covers the skill
            // files too, so a competing sync cannot pair its package with these skills.
            var needsPackage = package is not null && skills.Any(name => UsesAgenticCli(Path.Combine(skillsRoot, name)));
            using var gate = needsPackage ? await ContributorPackage.AcquireLockAsync(profileRoot, progress, cancellationToken).ConfigureAwait(false) : null;
            if (needsPackage)
            {
                activity = $"preparing {AgenticCliVersion.PackageId}";
                var readiness = await ContributorPackage.EnsureAsync(package!, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
                if (!readiness.Ready)
                {
                    progress.Failed($"{readiness.Summary} Installed skills were left unchanged.");
                    return 1;
                }

                progress.Progress(readiness.Summary);
                activity = "checking local skill files";
            }

            var allowedSkillsRoots = hosts.Select(host => Path.GetFullPath(Path.Combine(host, "skills"))).ToArray();

            var completed = 0;
            var failed = 0;
            var total = skills.Length * activeHosts.Length;
            foreach (var name in skills)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = Path.Combine(skillsRoot, name);
                if (!Directory.Exists(source))
                {
                    failed += activeHosts.Length;
                    progress.Progress($"{name} is not a repo-managed skill | {completed}/{total} verified, {failed} failed");
                    continue;
                }

                var files = ReadFiles(source).ToDictionary(file => file, file => Hash(Path.Combine(source, file)), FileNameComparer);
                var allowedInstallRoots = allowedSkillsRoots.Select(skillsDir => Path.Combine(skillsDir, name)).ToArray();
                foreach (var host in activeHosts)
                {
                    var install = Path.Combine(host, "skills", name);
                    try
                    {
                        EnsureRegularPath(host);
                        EnsureTrustedRootPath(Path.Combine(host, "skills"), allowedSkillsRoots);
                        EnsureTrustedRootPath(install, allowedInstallRoots);
                        var drift = VerifyInstall(source, install, files, verifyOnly, prune, cancellationToken);
                        if (drift.Count == 0)
                        {
                            completed++;
                            progress.Progress($"[PASS] {name} -> {install} ({files.Count} files identical) | {completed}/{total} verified, {failed} failed");
                            continue;
                        }

                        failed++;
                        progress.Progress($"[FAIL] {name} -> {install} ({drift.Count} drifted) | {completed}/{total} verified, {failed} failed");
                        foreach (var detail in drift)
                        {
                            output.WriteLine(detail);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failed++;
                        progress.Progress($"[FAIL] {name} -> {install}: {exception.Message} | {completed}/{total} verified, {failed} failed");
                    }
                }
            }

            if (failed > 0)
            {
                progress.Failed($"Install sync: {failed} installation checks failed.");
                return 1;
            }

            if (needsPackage)
            {
                // A subset is a valid request, but the other skills run the same CLI, so what they are is not left unsaid.
                var stale = Directory.GetDirectories(skillsRoot).Select(Path.GetFileName).OfType<string>()
                    .Except(skills, FileNameComparer).Order(StringComparer.Ordinal)
                    .Where(name => activeHosts.Any(host => IsOutdated(name, host)))
                    .ToArray();
                if (stale.Length > 0)
                {
                    progress.Warning($"Install sync: {stale.Length} other installed skill(s) use this CLI and differ from this checkout or cannot be read: {string.Join(", ", stale)}. Sync them too, or everything without -Skill.");
                }
            }

            progress.Complete("Install sync: verified, 0 drift.");
            return 0;

            // The requested skills are done, so whatever another installation holds only adds to the warning. The installed copy
            // counts too: it may call a command that its source no longer uses.
            bool IsOutdated(string name, string host)
            {
                var (source, install) = (Path.Combine(skillsRoot, name), Path.Combine(host, "skills", name));
                try
                {
                    EnsureRegularPath(host);
                    EnsureTrustedRootPath(Path.Combine(host, "skills"), allowedSkillsRoots);
                    EnsureTrustedRootPath(install, [.. allowedSkillsRoots.Select(root => Path.Combine(root, name))]);
                    return Directory.Exists(install) && (UsesAgenticCli(source) || UsesAgenticCli(install, allowRootLink: true)) &&
                        VerifyInstall(source, install, ReadFiles(source).ToDictionary(file => file, file => Hash(Path.Combine(source, file)), FileNameComparer), verifyOnly: true, prune: false, cancellationToken).Count > 0;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellationToken);
        }
    }

    private static bool UsesAgenticCli(string skill, bool allowRootLink = false) =>
        Directory.Exists(skill) && ReadFiles(skill, allowRootLink)
            .Where(relative => AgenticCliVersion.IsSkillDocument("skills/" + relative.Replace('\\', '/')))
            .Any(relative => AgenticCliVersion.UsesAgenticCli(File.ReadAllText(Path.Combine(skill, relative))));

    private static List<string> VerifyInstall(string source, string install, Dictionary<string, string> expected,
        bool verifyOnly, bool prune, CancellationToken cancellationToken)
    {
        if (verifyOnly && !Directory.Exists(install))
        {
            return ["  MISSING  skill installation"];
        }

        var actual = ReadFiles(install, allowRootLink: true).ToArray();
        if (!verifyOnly)
        {
            Directory.CreateDirectory(install);
        }

        var drift = new List<string>();
        foreach (var (relativePath, expectedHash) in expected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(install, relativePath);
            if (!verifyOnly)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!File.Exists(destination) || Hash(destination) != expectedHash)
                {
                    CopyAtomically(Path.Combine(source, relativePath), destination);
                }
            }

            if (!File.Exists(destination) || Hash(destination) != expectedHash)
            {
                drift.Add($"  DRIFT   {relativePath}");
            }
        }

        // Re-enumerate to verify the result, including unexpected files that could survive a rename.
        if (!verifyOnly)
        {
            actual = ReadFiles(install, allowRootLink: true).ToArray();
        }

        foreach (var extra in actual.Except(expected.Keys, FileNameComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (prune)
            {
                File.Delete(Path.Combine(install, extra));
            }
            else
            {
                drift.Add($"  EXTRA   {extra}");
            }
        }

        return drift;
    }

    private static IEnumerable<string> ReadFiles(string root, bool allowRootLink = false)
    {
        if (!allowRootLink)
        {
            EnsureRegularPath(root);
        }

        if (!Directory.Exists(root))
        {
            return [];
        }

        return Enumerate(new DirectoryInfo(root));

        IEnumerable<string> Enumerate(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
            {
                if (entry is DirectoryInfo && (entry.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                EnsureRegularPath(entry);
                if (entry is DirectoryInfo child)
                {
                    foreach (var file in Enumerate(child))
                    {
                        yield return file;
                    }
                }
                else
                {
                    yield return Path.GetRelativePath(root, entry.FullName);
                }
            }
        }
    }

    private static void EnsureTrustedRootPath(string path, IReadOnlyList<string> allowedTargets)
    {
        var info = new DirectoryInfo(path);
        if (info.Attributes == (FileAttributes)(-1) || (info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return;
        }

        var target = info.ResolveLinkTarget(returnFinalTarget: true);
        if (target is null)
        {
            throw new IOException($"Skill sync cannot resolve link at '{info.FullName}'.");
        }

        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
        var trusted = allowedTargets.Any(allowed =>
            FileNameComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowed)), resolved));
        if (!trusted)
        {
            throw new IOException($"Skill sync cannot follow a link at '{info.FullName}' targeting '{resolved}'.");
        }
    }

    private static void EnsureRegularPath(string path) => EnsureRegularPath(new DirectoryInfo(path));

    private static void EnsureRegularPath(FileSystemInfo entry)
    {
        if (entry.Attributes != (FileAttributes)(-1) && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Skill sync cannot follow a link at '{entry.FullName}'.");
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void CopyAtomically(string source, string destination)
    {
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, $".sync-{Guid.NewGuid():N}");
        try
        {
            File.Copy(source, staging);
            File.Move(staging, destination, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9]+(-[a-zA-Z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();
}
