using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// A disposable repository with ignored dummy files and linked worktrees, driven through the distributed script of
/// <c>git-worktree-hardlink</c> in Git's own POSIX shell. Git configuration is isolated from the machine.
/// </summary>
internal sealed class WorktreeHardlinkFixture : IDisposable
{
    private readonly TempDirectory root = new();
    private readonly Dictionary<string, string> environment;

    private WorktreeHardlinkFixture()
    {
        environment = new Dictionary<string, string>
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = root.File("gitconfig"), ["GIT_CONFIG_COUNT"] = "0",
            ["GIT_AUTHOR_NAME"] = "Test Author", ["GIT_COMMITTER_NAME"] = "Test Author",
            ["GIT_AUTHOR_EMAIL"] = "test@example.invalid", ["GIT_COMMITTER_EMAIL"] = "test@example.invalid",
        };
    }

    public string Root => root.Path;

    public string Primary => root.File("primary");

    public string HookPath => Path.Combine(Primary, ".git", "hooks", "post-checkout");

    /// <summary>The copy of the script that a test may delete, as an uninstalled skill would be.</summary>
    public string Script => root.File("worktree-hardlink.sh");

    /// <summary>Creates ignored <c>a.snk</c>, <c>b.snk</c>, <c>.local/settings.json</c> and <c>nested/c.snk</c>, and tracked <c>public.snk</c>.</summary>
    public static async Task<WorktreeHardlinkFixture> CreateAsync(string objectFormat = "sha1")
    {
        var fixture = new WorktreeHardlinkFixture();
        try
        {
            File.WriteAllText(fixture.root.File("gitconfig"), "[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n");
            File.Copy(SkillScript.Path("skills/git-worktree-hardlink/scripts/worktree-hardlink.sh"), fixture.Script);
            Directory.CreateDirectory(fixture.Primary);
            await fixture.GitAsync(fixture.Primary, "init", "--initial-branch=trunk", "--template=", $"--object-format={objectFormat}");
            fixture.Write(".gitignore", "*.snk\n!public.snk\n.local/\n");
            fixture.Write("public.snk", "tracked");
            fixture.Write("a.snk", "dummy a");
            fixture.Write("b.snk", "dummy b");
            fixture.Write("nested/c.snk", "dummy c");
            fixture.Write(".local/settings.json", "dummy settings");
            await fixture.GitAsync(fixture.Primary, "add", "--all");
            await fixture.GitAsync(fixture.Primary, "commit", "-m", "base");
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    public string InPrimary(string relative) => Path.Combine(Primary, relative);

    public string Write(string relative, string content)
    {
        var path = InPrimary(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string WriteHook(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    /// <summary>Adds a linked worktree with ordinary Git and returns its path and everything Git and its hook printed.</summary>
    public async Task<(string Path, string Output)> AddWorktreeAsync(string name)
    {
        var path = root.File(name);
        return (path, await GitAsync(Primary, "worktree", "add", "-b", name, "--", path));
    }

    /// <summary>Whether both paths name one regular file: a change through one is visible through the other.</summary>
    public bool Shares(string worktree, string relative)
    {
        var link = new FileInfo(Path.Combine(worktree, relative));
        if (!link.Exists || link.LinkTarget is not null)
        {
            return false;
        }

        var source = InPrimary(relative);
        var original = File.ReadAllText(source);
        var marker = original + Guid.NewGuid();
        File.WriteAllText(source, marker);
        var shared = File.ReadAllText(link.FullName) == marker;
        File.WriteAllText(source, original);
        return shared;
    }

    public async Task<string[]> ConfiguredAsync()
    {
        var result = await RunAsync("git", Primary, ["config", "--local", "--get-all", "localworktree.linkFile"]);
        return result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await RunAsync("git", directory, arguments);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)}: {result.Stdout}{result.Stderr}");
        return result.Stdout + result.Stderr;
    }

    /// <summary>Runs the script in the primary checkout and returns its complete output after checking the exit code.</summary>
    public Task<string> ToolAsync(int expected, params string[] arguments) => ToolInAsync(Primary, expected, arguments);

    public async Task<string> ToolInAsync(string directory, int expected, params string[] arguments)
    {
        var result = await RunAsync(Shell, directory, [Script, .. arguments]);
        var output = result.Stdout + result.Stderr;
        Assert.True(result.ExitCode == expected, $"{string.Join(' ', arguments)}: expected exit {expected}, got {result.ExitCode}. {output}");
        return output;
    }

    /// <summary>Runs the script with a replacement for <c>ln</c>, which stands in for a filesystem without hard links.</summary>
    public async Task<string> ToolWithLnAsync(string body, int expected, params string[] arguments)
    {
        WriteHook(Path.Combine(root.File("fake"), "ln"), "#!/bin/sh\n" + body + "\n");
        var result = await RunAsync(Shell, Primary, ["-c", "PATH=$(cd ../fake && pwd):$PATH; export PATH; exec sh \"$0\" \"$@\"", Script, .. arguments]);
        Assert.True(result.ExitCode == expected, $"expected exit {expected}, got {result.ExitCode}. {result.Stdout}{result.Stderr}");
        return result.Stdout + result.Stderr;
    }

    /// <summary>Runs the script with a replacement for <c>cp</c> that interrupts it while it writes the configuration.</summary>
    public async Task ToolInterruptedAsync(params string[] arguments)
    {
        WriteHook(Path.Combine(root.File("interrupt"), "cp"), "#!/bin/sh\ncase $* in *config.lock) kill -TERM \"$PPID\"; exit 1 ;; esac\nexec /bin/cp \"$@\"\n");
        var result = await RunAsync(Shell, Primary, ["-c", "PATH=$(cd ../interrupt && pwd):$PATH; export PATH; exec sh \"$0\" \"$@\"", Script, .. arguments]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("cannot write", result.Stderr, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        // Git protects loose objects with the Windows ReadOnly attribute.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", options))
        {
            file.IsReadOnly = false;
        }

        root.Dispose();
    }

    private static string Shell { get; } = LocateShell();

    private Task<SkillScriptResult> RunAsync(string program, string directory, IReadOnlyList<string> arguments) =>
        SkillScript.RunAsync(program, arguments, directory, environment, TestContext.Current.CancellationToken);

    private static string LocateShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "/bin/sh";
        }

        // Git for Windows brings its shell along: <installation>/<flavor>/bin/git.exe and <installation>/bin/sh.exe.
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(directory => File.Exists(Path.Combine(directory, "git.exe")))
            .SelectMany(directory => new[] { Path.Combine(directory, "..", "bin", "sh.exe"), Path.Combine(directory, "..", "..", "bin", "sh.exe") })
            .Select(Path.GetFullPath)
            .First(File.Exists);
    }
}
