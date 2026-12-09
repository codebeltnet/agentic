using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// The Codex runner's path model, in process: comparable spellings, root containment, runtime ambient-skill access
/// detection against the exact discovered paths, Windows short-path spellings, and bounded removal of the physical
/// projection. Ported from <c>test-codex-paths.ps1</c> and the projection cases of <c>test-windows-process-ownership.ps1</c>.
/// </summary>
public sealed class CodexRunnerPathsTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string Ambient = Path.Combine(Path.GetTempPath(), "ambient user", ".agents", "skills", "candidate", "SKILL.md");
    private static readonly string Staged = Path.Combine(Path.GetTempPath(), "isolated-run", "skill", "candidate");

    [Fact]
    public async Task AuthOnlyHome_ShouldKeepTheSubscriptionCredentialCopyOwnerOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new TempDirectory();
        var credential = source.File("auth.json");
        File.WriteAllText(credential, "{\"tokens\":\"secret\"}");

        var home = CodexEvalRunner.CreateAuthOnlyHome(new CodexEvalRunner.AuthSource("subscription_file", "auth.json", credential));
        try
        {
            Assert.Equal("{\"tokens\":\"secret\"}", File.ReadAllText(home.AuthPath));
            Assert.True(await Agentic.Tooling.Execution.PrivateCacheDirectory.IsPrivatePathAsync(home.Path, isDirectory: true, requirePrivateRead: true, ct), home.Path);
            Assert.True(await Agentic.Tooling.Execution.PrivateCacheDirectory.IsPrivatePathAsync(home.AuthPath, isDirectory: false, requirePrivateRead: true, ct), home.AuthPath);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(home.Path));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(home.AuthPath));
            }
        }
        finally
        {
            Directory.Delete(home.Path, recursive: true);
        }
    }

    [Fact]
    public void ComparablePaths_ShouldBeIdempotentAndContainOnlyTrueDescendants()
    {
        var comparable = CodexEvalRunner.ToComparablePath(Ambient);

        Assert.Equal(comparable, CodexEvalRunner.ToComparablePath(comparable));
        Assert.True(CodexEvalRunner.IsPathInsideComparableRoot(Staged, Path.Combine(Staged, "FORMS.md")));
        Assert.True(CodexEvalRunner.IsPathInsideComparableRoot(Staged, Staged));
        Assert.False(CodexEvalRunner.IsPathInsideComparableRoot(Staged, Staged + "-other/FORMS.md"), "a sibling with the same prefix is not a descendant");
    }

    [Theory]
    [InlineData("command")]
    [InlineData("file")]
    public void RuntimeAccess_ShouldFailClosedWhenTheWorkerTouchesAnAmbientSkill(string access)
    {
        var commands = access == "command" ? [new JsonObject { ["command"] = $"Get-Content -Raw '{Ambient}'", ["status"] = "completed", ["exit_code"] = 0 }] : Array.Empty<JsonObject>();
        var files = access == "file" ? [new JsonObject { ["type"] = "file_change", ["changes"] = new JsonArray(new JsonObject { ["path"] = Ambient }) }] : Array.Empty<JsonObject>();

        var observation = CodexEvalRunner.UpdateNativeSkillRuntimeAccessEvidence(Isolation(Ambient), commands, files, Staged);

        Assert.Contains("ambient_skill_access_detected", observation.Evidence["failures"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(observation.Verified);
    }

    [Fact]
    public void RuntimeAccess_ShouldAllowTheStagedCandidateCopy()
    {
        var commands = new[] { new JsonObject { ["command"] = $"Get-Content '{Path.Combine(Staged, "FORMS.md")}'" } };

        var observation = CodexEvalRunner.UpdateNativeSkillRuntimeAccessEvidence(Isolation(Ambient, Path.Combine(Staged, "SKILL.md")), commands, [], Staged);

        Assert.Empty(observation.Evidence["ambient_skill_accesses_detected"]!.AsArray());
    }

    [Fact]
    public void ShortPaths_ShouldExpandToTheirLongSpellingOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("/tmp/a b", RunnerContracts.ToComparablePath("/tmp/a b/"));
            return;
        }

        // TEMP itself can contain a short user-profile component; derive its long spelling with Win32, independently of
        // the helper under test.
        var tempRoot = LongPath(Path.GetTempPath()).TrimEnd('\\', '/');
        var root = Path.Combine(tempRoot, "agentic-paths-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "long directory [literal] æ")).FullName;
            var file = Path.Combine(directory, "long filename [literal].json");
            File.WriteAllText(file, "{}");
            var missing = Path.Combine(directory, "missing parent", "child", "file.json");
            foreach (var path in new[] { directory, file, missing, Path.GetPathRoot(directory)! })
            {
                Assert.Equal(Trimmed(Path.GetFullPath(path)), RunnerContracts.ToComparablePath(path));
            }

            Assert.Equal(directory, RunnerContracts.ToComparablePath(Path.Combine(directory, "..", "long directory [literal] æ")));
            var shortCases = 0;
            foreach (var path in new[] { directory, file, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                var shortPath = ShortPath(path);
                if (string.Equals(shortPath, path, StringComparison.OrdinalIgnoreCase)) continue; // 8.3 names may be disabled on the volume.
                Assert.True(RunnerContracts.IsExactObservedPath(path, shortPath), $"short spelling {shortPath} matches {path}");
                if (Directory.Exists(path))
                {
                    const string tail = "missing parent/child/file.json";
                    Assert.True(RunnerContracts.IsExactObservedPath(Path.Combine(path, tail), Path.Combine(shortPath, tail)), "a missing tail keeps the expansion of its existing short parent");
                }

                shortCases++;
            }

            TestOutput.WriteLine($"{shortCases} native short-path cases");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RemoveExecutionProjection_ShouldRetryATransientFailureThenRetainALockedProjection()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "agentic-codex-projection-" + Guid.NewGuid().ToString("N"))).FullName;
        var projection = new CodexEvalRunner.ExecutionProjection(root, null!, null!, root, root, null, []);
        try
        {
            var attempts = 0;
            Assert.Null(CodexEvalRunner.RemoveExecutionProjection(projection, path =>
            {
                if (++attempts == 1) throw new IOException("transient sharing violation");
                Directory.Delete(path, recursive: true);
            }));
            Assert.Equal(2, attempts);
            Assert.False(Directory.Exists(root));

            Directory.CreateDirectory(root);
            var retained = CodexEvalRunner.RemoveExecutionProjection(projection, _ => throw new IOException("persistently locked"));
            Assert.NotNull(retained);
            Assert.Contains("Retained", retained, StringComparison.Ordinal);
            Assert.Contains(root, retained, StringComparison.Ordinal);
            Assert.True(Directory.Exists(root), "a projection that cannot be removed is retained with its diagnostic");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RemoveExecutionProjection_ShouldRefuseAPathOutsideTheTemporaryDirectory()
    {
        var projection = new CodexEvalRunner.ExecutionProjection(Path.Combine(Path.GetTempPath(), "not-a-projection"), null!, null!, string.Empty, string.Empty, null, []);

        Assert.Throws<InvalidOperationException>(() => CodexEvalRunner.RemoveExecutionProjection(projection, _ => throw new InvalidOperationException("must not delete")));
    }

    private static JsonObject Isolation(params string[] observed) => new()
    {
        ["ambient_skill_paths_observed"] = new JsonArray(observed.Select(p => (JsonNode?)p).ToArray()),
        ["failures"] = new JsonArray(),
    };

    /// <summary>The comparable spelling: full, without a trailing separator unless it is the root itself.</summary>
    private static string Trimmed(string full) => full.Length > Path.GetPathRoot(full)!.Length ? full.TrimEnd('\\', '/') : full;

    private static string LongPath(string path) => Native(GetLongPathNameW, path);

    private static string ShortPath(string path) => Native(GetShortPathNameW, path);

    private static string Native(Func<string, char[], uint, uint> call, string path)
    {
        var buffer = new char[32768];
        var length = call(path, buffer, (uint)buffer.Length);
        Assert.True(length > 0 && length < buffer.Length, "cannot query the native spelling of " + path);
        return new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, [Out] char[] lpszShortPath, uint cchBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);
}
