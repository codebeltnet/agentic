#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../src/Codebelt.Agentic.Cli/Execution/GitProcess.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/ExecutableResolver.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Black-box tests for the repair-roslyn-multiproject-artifacts capability of the Codebelt.Agentic.Cli tool.
if (args.Length < 1 || !File.Exists(args[0]))
{
    throw new ArgumentException("Pass the built agentic.dll.");
}

var app = Path.GetFullPath(args[0]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
var testRoot = Path.GetFullPath(Path.Combine(tempRoot, "agent-smith-roslyn-artifact-" + Guid.NewGuid().ToString("N")));
if (!testRoot.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException($"Test workspace escaped the temporary root: {testRoot}");
}

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));

static void WriteUtf8Fixture(string path, string text, bool bom = false)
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

async Task<Git.Result> InvokeRepairAsync(params string[] toolArgs)
{
    var startInfo = Git.CreateStartInfo(dotnet, testRoot, [app, "repair-roslyn-multiproject-artifacts", .. toolArgs]);
    return await Git.RunProcessAsync(startInfo, stop.Token);
}

static void AssertEqual<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message} Expected: [{expected}] Actual: [{actual}]");
    }
}

try
{
    Directory.CreateDirectory(testRoot);
    var recoverable = Path.Combine(testRoot, "Recoverable.cs");
    var blockedRecoverable = Path.Combine(testRoot, "BlockedRecoverable.cs");
    var unsafeFile = Path.Combine(testRoot, "Unsafe.cs");
    var unsupportedLocalized = Path.Combine(testRoot, "UnsupportedLocalized.cs");
    var clean = Path.Combine(testRoot, "Clean.cs");
    var progressPath = Path.Combine(testRoot, "repair-progress.json");
    const string crlf = "\r\n";
    const string lf = "\n";

    var recoverableText =
        "using System;" + crlf +
        "<<<<<<< TODO: Unmerged change from project 'Example(net9.0)', Before:" + crlf +
        "namespace Example" + crlf +
        "{" + crlf +
        "    public sealed class Widget { }" + crlf +
        "}" + crlf +
        "=======" + crlf +
        "namespace Example;" + lf +
        "" + lf +
        "public sealed class Widget { }" + lf +
        ">>>>>>> After" + lf +
        "" + lf +
        "namespace Example;" + lf +
        "" + lf +
        "public sealed class Widget { }" + lf;
    WriteUtf8Fixture(recoverable, recoverableText, bom: true);

    var beforeCheck = File.ReadAllBytes(recoverable);
    var check = await InvokeRepairAsync("--path", recoverable, "--progress-file", progressPath);
    AssertEqual(0, check.Code, "Check mode should accept the proven duplicate artifact.");
    if (!Regex.IsMatch(check.Output, "\"status\":\\s*\"recoverable\"")) throw new InvalidOperationException("Check mode did not report recoverable status.");
    if (!Regex.IsMatch(check.Output, "\"pattern\":\\s*\"whole-document-namespace-conversion\"")) throw new InvalidOperationException("Check mode did not identify the supported structural pattern.");
    if (!check.Error.Contains("[START]", StringComparison.Ordinal) || !check.Error.Contains("[COMPLETE]", StringComparison.Ordinal)) throw new InvalidOperationException("Check mode did not emit stderr observability lines.");
    using (var progressDoc = JsonDocument.Parse(File.ReadAllText(progressPath)))
    {
        AssertEqual("succeeded", progressDoc.RootElement.GetProperty("state").GetString(), "Progress file should record succeeded terminal state.");
    }
    AssertEqual(Convert.ToHexString(beforeCheck), Convert.ToHexString(File.ReadAllBytes(recoverable)), "Check mode changed the file.");

    // Reject --progress-file overlapping a target source file.
    var overlap = await InvokeRepairAsync("-Path", recoverable, "--progress-file", recoverable);
    AssertEqual(1, overlap.Code, "Progress file overlapping a source file should be rejected.");
    AssertEqual(Convert.ToHexString(beforeCheck), Convert.ToHexString(File.ReadAllBytes(recoverable)), "Rejected progress file overlap modified the source file.");

    // PowerShell-style -Path and -Apply must also work.
    var apply = await InvokeRepairAsync("-Path", recoverable, "-Apply");
    AssertEqual(0, apply.Code, "Apply mode should repair the proven duplicate artifact.");
    if (!Regex.IsMatch(apply.Output, "\"status\":\\s*\"repaired\"")) throw new InvalidOperationException("Apply mode did not report repaired status.");
    var repairedBytes = File.ReadAllBytes(recoverable);
    if (!(repairedBytes[0] == 0xEF && repairedBytes[1] == 0xBB && repairedBytes[2] == 0xBF)) throw new InvalidOperationException("UTF-8 BOM was not preserved.");
    var repairedText = Encoding.UTF8.GetString(repairedBytes, 3, repairedBytes.Length - 3);
    AssertEqual("using System;\n\nnamespace Example;\n\npublic sealed class Widget { }\n", repairedText, "Recovered content was not the complete After document.");
    AssertEqual(1, Regex.Matches(repairedText, "namespace Example;").Count, "Namespace conversion was duplicated.");

    var secondApply = await InvokeRepairAsync("-Path", recoverable, "-Apply", "--quiet", "--no-heartbeat");
    AssertEqual(0, secondApply.Code, "Repair should be idempotent.");
    if (!Regex.IsMatch(secondApply.Output, "\"status\":\\s*\"clean\"")) throw new InvalidOperationException("Second apply did not report a clean file.");
    if (secondApply.Error.Contains("[START]", StringComparison.Ordinal)) throw new InvalidOperationException("--quiet should suppress [START] on stderr.");

    var unsafeText = recoverableText.Replace("public sealed class Widget { }" + lf + ">>>>>>> After", "public sealed class Different { }" + lf + ">>>>>>> After");
    WriteUtf8Fixture(unsafeFile, unsafeText);
    var unsafeBefore = File.ReadAllBytes(unsafeFile);
    var unsafeResult = await InvokeRepairAsync("-Path", unsafeFile, "-Apply");
    AssertEqual(2, unsafeResult.Code, "Mismatched After content should fail closed.");
    if (!Regex.IsMatch(unsafeResult.Output, "\"status\":\\s*\"unsafe\"")) throw new InvalidOperationException("Unsafe artifact was not reported.");
    AssertEqual(Convert.ToHexString(unsafeBefore), Convert.ToHexString(File.ReadAllBytes(unsafeFile)), "Unsafe artifact was modified.");

    var unsupportedLocalizedText =
        "namespace Example;" + lf +
        "" + lf +
        "public sealed class Localized" + lf +
        "{" + lf +
        "    /* Unmerged change from project 'Example(net9.0)'" + lf +
        "    Before:" + lf +
        "    if (value) { Execute(); }" + lf +
        "    After:" + lf +
        "    if (value)" + lf +
        "    {" + lf +
        "        Execute();" + lf +
        "    }" + lf +
        "    */" + lf +
        "}" + lf;
    WriteUtf8Fixture(unsupportedLocalized, unsupportedLocalizedText);
    var unsupportedBefore = File.ReadAllBytes(unsupportedLocalized);
    var unsupportedResult = await InvokeRepairAsync("-Path", unsupportedLocalized, "-Apply");
    AssertEqual(2, unsupportedResult.Code, $"An unsupported localized artifact should fail closed. Output: {unsupportedResult.Output}");
    if (!Regex.IsMatch(unsupportedResult.Output, "\"pattern\":\\s*\"unrecognized\"")) throw new InvalidOperationException("Unsupported artifact was not reported as an unrecognized pattern.");
    AssertEqual(Convert.ToHexString(unsupportedBefore), Convert.ToHexString(File.ReadAllBytes(unsupportedLocalized)), "Unsupported localized artifact was modified.");

    WriteUtf8Fixture(blockedRecoverable, recoverableText);
    var blockedBefore = File.ReadAllBytes(blockedRecoverable);
    var blockedResult = await InvokeRepairAsync("-Path", testRoot, "-Apply");
    AssertEqual(2, blockedResult.Code, "Directory apply should fail when any artifact is unsafe.");
    AssertEqual(Convert.ToHexString(blockedBefore), Convert.ToHexString(File.ReadAllBytes(blockedRecoverable)), "Directory apply partially repaired a file despite an unsafe sibling artifact.");

    WriteUtf8Fixture(clean, "namespace Example;\n\npublic sealed class Clean { }\n");
    var directoryResult = await InvokeRepairAsync("-Path", testRoot);
    AssertEqual(2, directoryResult.Code, "Directory scan should surface the unsafe fixture.");
    if (!directoryResult.Output.Contains("Clean.cs", StringComparison.Ordinal) || !Regex.IsMatch(directoryResult.Output, "\"status\":\\s*\"clean\""))
    {
        throw new InvalidOperationException("Directory scan did not report the clean fixture.");
    }

    Console.Out.WriteLine("All Roslyn multi-project artifact repair tests passed.");
    return 0;
}
finally
{
    if (Directory.Exists(testRoot))
    {
        Directory.Delete(testRoot, recursive: true);
    }
}
