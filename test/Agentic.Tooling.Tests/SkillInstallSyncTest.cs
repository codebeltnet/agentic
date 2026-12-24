using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public sealed class SkillInstallSyncTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Sync_ShouldVerifyAllCopiesAndExcludeBuildOutputAsync()
    {
        using var temp = new TempDirectory();
        const string skill = "example-skill";
        var source = temp.File("repo/skills/" + skill);
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "canonical");
        File.WriteAllText(Path.Combine(source, "bin", "built"), "ignored");
        var profile = temp.File("profile");
        var hosts = new[] { ".claude", ".agents", ".gemini/antigravity-cli" };
        var installs = hosts.Select(host => Path.Combine(profile, host, "skills", skill)).ToArray();
        foreach (var host in hosts)
        {
            Directory.CreateDirectory(Path.Combine(profile, host));
        }

        using var log = new StringWriter();
        var cancellation = TestContext.Current.CancellationToken;
        Task<int> Run(bool verifyOnly = false, bool prune = false) =>
            SkillInstallSync.RunAsync(temp.File("repo"), profile, [skill], verifyOnly, prune, log, cancellation);

        Assert.Equal(1, await Run(verifyOnly: true));
        Assert.All(installs, install => Assert.False(Directory.Exists(install)));
        Assert.Equal(0, await Run());
        foreach (var install in installs)
        {
            Assert.Equal("canonical", File.ReadAllText(Path.Combine(install, "SKILL.md")));
            Assert.False(Directory.Exists(Path.Combine(install, "bin")));
        }

        var drift = Path.Combine(installs[0], "SKILL.md");
        var extra = Path.Combine(installs[1], "retired.md");
        File.WriteAllText(drift, "drift");
        File.WriteAllText(extra, "removed in source");
        Assert.Equal(1, await Run(verifyOnly: true));
        Assert.Equal("drift", File.ReadAllText(drift));
        Assert.Contains("EXTRA", log.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await Run());
        Assert.True(File.Exists(extra));
        Assert.Equal(0, await Run(prune: true));
        Assert.False(File.Exists(extra));
        Assert.Equal(0, await Run(verifyOnly: true));
    }

    [Fact]
    public async Task Sync_ShouldRejectTraversalBeforeCopyingAnySkillAsync()
    {
        using var temp = new TempDirectory();
        var source = temp.File("repo/skills/valid");
        var profile = temp.File("profile");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(Path.Combine(profile, ".agents"));
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "canonical");
        using var log = new StringWriter();

        var exit = await SkillInstallSync.RunAsync(temp.File("repo"), profile, ["valid,../elsewhere"],
            verifyOnly: false, prune: true, log, TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("Invalid skill name", log.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(profile, ".agents", "skills")));
    }

    [Fact]
    public async Task Sync_ShouldAllowTrustedHostSkillLinksAndRejectExternalLinksAsync()
    {
        using var temp = new TempDirectory();
        const string skill = "example-skill";
        var source = temp.File("repo/skills/" + skill);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "SKILL.md"), "canonical");

        var profile = temp.File("profile");
        var agentsSkill = Path.Combine(profile, ".agents", "skills", skill);
        var claudeSkills = Path.Combine(profile, ".claude", "skills");
        var claudeSkill = Path.Combine(claudeSkills, skill);
        Directory.CreateDirectory(agentsSkill);
        Directory.CreateDirectory(claudeSkills);
        CreateDirectoryLink(claudeSkill, agentsSkill);

        using var log = new StringWriter();
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Equal(0, await SkillInstallSync.RunAsync(temp.File("repo"), profile, [skill], verifyOnly: false, prune: false, log, cancellation));
        Assert.Equal("canonical", File.ReadAllText(Path.Combine(agentsSkill, "SKILL.md")));
        Assert.Equal(0, await SkillInstallSync.RunAsync(temp.File("repo"), profile, [skill], verifyOnly: true, prune: false, log, cancellation));

        Directory.Delete(claudeSkill);
        var outside = temp.File("outside");
        Directory.CreateDirectory(outside);
        CreateDirectoryLink(claudeSkill, outside);

        using var rejectedLog = new StringWriter();
        Assert.Equal(1, await SkillInstallSync.RunAsync(temp.File("repo"), profile, [skill], verifyOnly: false, prune: true, rejectedLog, cancellation));
        Assert.Contains("cannot follow a link", rejectedLog.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(outside, "SKILL.md")));
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            return;
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
    }
}
