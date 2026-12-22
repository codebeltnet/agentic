using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Codebelt.Agentic.Cli.AgentSmith;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Deterministic in-process unit tests for <see cref="RepairRoslynArtifactsCommand"/> plus a representative
/// out-of-process CLI test for <c>repair-roslyn-multiproject-artifacts</c>.
/// </summary>
public sealed class AgentSmithRepairTest(ITestOutputHelper output) : Test(output)
{
    private const string CrLf = "\r\n";
    private const string Lf = "\n";

    private static readonly string RecoverableFixture =
        "using System;" + CrLf +
        "<<<<<<< TODO: Unmerged change from project 'Example(net9.0)', Before:" + CrLf +
        "namespace Example" + CrLf +
        "{" + CrLf +
        "    public sealed class Widget { }" + CrLf +
        "}" + CrLf +
        "=======" + CrLf +
        "namespace Example;" + Lf +
        "" + Lf +
        "public sealed class Widget { }" + Lf +
        ">>>>>>> After" + Lf +
        "" + Lf +
        "namespace Example;" + Lf +
        "" + Lf +
        "public sealed class Widget { }" + Lf;

    private static readonly string UnsupportedLocalizedFixture =
        "namespace Example;" + Lf +
        "" + Lf +
        "public sealed class Localized" + Lf +
        "{" + Lf +
        "    /* Unmerged change from project 'Example(net9.0)'" + Lf +
        "    Before:" + Lf +
        "    if (value) { Execute(); }" + Lf +
        "    After:" + Lf +
        "    if (value)" + Lf +
        "    {" + Lf +
        "        Execute();" + Lf +
        "    }" + Lf +
        "    */" + Lf +
        "}" + Lf;

    [Fact]
    public void CheckMode_ShouldAcceptRecoverableArtifactPreserveFileAndWriteProgress()
    {
        using var temp = new TempDirectory();
        var recoverable = temp.File("Recoverable.cs");
        var progressPath = temp.File("repair-progress.json");
        WriteUtf8(recoverable, RecoverableFixture, bom: true);
        var before = File.ReadAllBytes(recoverable);

        var (code, stdout, stderr) = InvokeInProcess("--path", recoverable, "--progress-file", progressPath);

        Assert.Equal(0, code);
        Assert.Matches("\"status\":\\s*\"recoverable\"", stdout);
        Assert.Matches("\"pattern\":\\s*\"whole-document-namespace-conversion\"", stdout);
        Assert.Contains("[START]", stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", stderr, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(File.ReadAllText(progressPath)))
        {
            Assert.Equal("succeeded", doc.RootElement.GetProperty("state").GetString());
        }

        Assert.Equal(before, File.ReadAllBytes(recoverable));
    }

    [Fact]
    public void ProgressFileOverlappingTarget_ShouldFailWithoutModifyingSource()
    {
        using var temp = new TempDirectory();
        var recoverable = temp.File("Recoverable.cs");
        WriteUtf8(recoverable, RecoverableFixture, bom: true);
        var before = File.ReadAllBytes(recoverable);

        var (code, _, _) = InvokeInProcess("-Path", recoverable, "--progress-file", recoverable);

        Assert.Equal(1, code);
        Assert.Equal(before, File.ReadAllBytes(recoverable));
    }

    [Fact]
    public void ApplyMode_ShouldRepairPreserveUtf8BomAndBeIdempotent()
    {
        using var temp = new TempDirectory();
        var recoverable = temp.File("Recoverable.cs");
        WriteUtf8(recoverable, RecoverableFixture, bom: true);

        var (applyCode, applyStdout, _) = InvokeInProcess("-Path", recoverable, "-Apply");
        Assert.Equal(0, applyCode);
        Assert.Matches("\"status\":\\s*\"repaired\"", applyStdout);

        var repairedBytes = File.ReadAllBytes(recoverable);
        Assert.True(repairedBytes.Length >= 3 && repairedBytes[0] == 0xEF && repairedBytes[1] == 0xBB && repairedBytes[2] == 0xBF);
        var repairedText = Encoding.UTF8.GetString(repairedBytes, 3, repairedBytes.Length - 3);
        Assert.Equal("using System;\n\nnamespace Example;\n\npublic sealed class Widget { }\n", repairedText);
        Assert.Equal(1, Regex.Count(repairedText, "namespace Example;"));

        var (secondCode, secondStdout, secondStderr) = InvokeInProcess("-Path", recoverable, "-Apply", "--quiet", "--no-heartbeat");
        Assert.Equal(0, secondCode);
        Assert.Matches("\"status\":\\s*\"clean\"", secondStdout);
        Assert.DoesNotContain("[START]", secondStderr, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsafeAndUnsupportedArtifacts_ShouldFailClosedWithoutModifyingFiles()
    {
        using var temp = new TempDirectory();
        var unsafeFile = temp.File("Unsafe.cs");
        var unsafeText = RecoverableFixture.Replace("public sealed class Widget { }" + Lf + ">>>>>>> After", "public sealed class Different { }" + Lf + ">>>>>>> After", StringComparison.Ordinal);
        WriteUtf8(unsafeFile, unsafeText);
        var unsafeBefore = File.ReadAllBytes(unsafeFile);

        var (unsafeCode, unsafeStdout, _) = InvokeInProcess("-Path", unsafeFile, "-Apply");
        Assert.Equal(2, unsafeCode);
        Assert.Matches("\"status\":\\s*\"unsafe\"", unsafeStdout);
        Assert.Equal(unsafeBefore, File.ReadAllBytes(unsafeFile));

        var localizedFile = temp.File("UnsupportedLocalized.cs");
        WriteUtf8(localizedFile, UnsupportedLocalizedFixture);
        var localizedBefore = File.ReadAllBytes(localizedFile);

        var (localizedCode, localizedStdout, _) = InvokeInProcess("-Path", localizedFile, "-Apply");
        Assert.Equal(2, localizedCode);
        Assert.Matches("\"pattern\":\\s*\"unrecognized\"", localizedStdout);
        Assert.Equal(localizedBefore, File.ReadAllBytes(localizedFile));
    }

    [Fact]
    public void DirectoryApply_ShouldBeAllOrNothingAndReportCleanFilesOnScan()
    {
        using var temp = new TempDirectory();
        var blockedRecoverable = temp.File("BlockedRecoverable.cs");
        var unsafeFile = temp.File("Unsafe.cs");
        var cleanFile = temp.File("Clean.cs");
        WriteUtf8(blockedRecoverable, RecoverableFixture);
        WriteUtf8(unsafeFile, UnsupportedLocalizedFixture);
        WriteUtf8(cleanFile, "namespace Example;\n\npublic sealed class Clean { }\n");
        var blockedBefore = File.ReadAllBytes(blockedRecoverable);

        var (applyCode, _, _) = InvokeInProcess("-Path", temp.Path, "-Apply");
        Assert.Equal(2, applyCode);
        Assert.Equal(blockedBefore, File.ReadAllBytes(blockedRecoverable));

        var (scanCode, scanStdout, _) = InvokeInProcess("-Path", temp.Path);
        Assert.Equal(2, scanCode);
        Assert.Contains("Clean.cs", scanStdout, StringComparison.Ordinal);
        Assert.Matches("\"status\":\\s*\"clean\"", scanStdout);
    }

    [Fact]
    public void InvalidInvocations_ShouldExplainThemselvesOnStderrOnly()
    {
        using var temp = new TempDirectory();
        var missing = temp.File("missing.cs");

        var help = InvokeInProcess("--help");
        var unknownOption = InvokeInProcess("--unknown");
        var missingPath = InvokeInProcess("--path", missing);

        Assert.Equal((0, string.Empty), (help.ExitCode, help.Stdout));
        Assert.Contains("--apply", help.Stderr, StringComparison.Ordinal);
        Assert.Equal((1, string.Empty), (unknownOption.ExitCode, unknownOption.Stdout));
        Assert.Contains("unknown", unknownOption.Stderr, StringComparison.Ordinal);
        Assert.Contains("--apply", unknownOption.Stderr, StringComparison.Ordinal);
        Assert.Equal((1, string.Empty), (missingPath.ExitCode, missingPath.Stdout));
        Assert.Contains(missing, missingPath.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldRepairArtifactEndToEndThroughBuiltAgenticAssembly()
    {
        using var temp = new TempDirectory();
        var recoverable = temp.File("Recoverable.cs");
        WriteUtf8(recoverable, RecoverableFixture, bom: true);

        var result = await SkillScript.RunAsync(
            "dotnet",
            [.. AgenticCli.Command("repair-roslyn-multiproject-artifacts"), "--path", recoverable, "--apply"],
            temp.Path,
            null,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Matches("\"status\":\\s*\"repaired\"", result.Stdout);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Stdout, string Stderr) InvokeInProcess(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = RepairRoslynArtifactsCommand.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static void WriteUtf8(string path, string text, bool bom = false)
    {
        var content = new UTF8Encoding(false).GetBytes(text);
        if (!bom)
        {
            File.WriteAllBytes(path, content);
            return;
        }

        var bytes = new byte[content.Length + 3];
        bytes[0] = 0xEF;
        bytes[1] = 0xBB;
        bytes[2] = 0xBF;
        Array.Copy(content, 0, bytes, 3, content.Length);
        File.WriteAllBytes(path, bytes);
    }
}
