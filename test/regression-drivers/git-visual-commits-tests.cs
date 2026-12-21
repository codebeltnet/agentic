#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../src/Codebelt.Agentic.Cli/Execution/GitProcess.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/ExecutableResolver.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs

using System.Diagnostics;
using Agentic.Tooling.Execution;
using System.Text.Json.Nodes;

// A copy of this app named `gh` is first on PATH, so no case reaches GitHub.
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "gh") return FakeGitHub.Run(args);

if (args.Length < 1 || !File.Exists(args[0])) throw new ArgumentException("Pass the built agentic.dll, then optional case name filters.");
var app = Path.GetFullPath(args[0]);
var watch = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var root = Path.Combine(Path.GetTempPath(), "git-visual-commits-test-" + Guid.NewGuid().ToString("N")[..12]);
var shim = Path.Combine(root, "shim");
var noGh = Path.Combine(root, "no-gh");
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;

var cases = new List<Case>();
void Subject(string name, string subject, bool pass, string mode = "Forbidden", params string[] expected) =>
    cases.Add(new(name, ["subject", "--subject", subject, "--prefix-mode", mode], pass, expected));
void Summary(string name, string[] lines, bool pass, string mode = "Forbidden", params string[] expected) =>
    cases.Add(new(name, ["summary", .. lines.SelectMany(line => new[] { "--line", line }), "--prefix-mode", mode], pass, expected));
void Trailer(string name, string message, bool pass, bool allow = false, string resolver = "never", params string[] expected) =>
    cases.Add(new(name, ["trailers", "-Message", message, .. allow ? new[] { "-AllowVerifiedCoAuthors" } : []], pass, expected, resolver));

// Subject cases carried over unchanged from the former PowerShell test-commit-subject.ps1.
Subject("valid default subject", "💬 update changelog for v10.0.10", true);
Subject("valid description with identifier", "🐛 handle OAuth callback failure", true);
Subject("valid opt-in prefix", "🐛 fix: handle missing release tag", true, "Required");
Subject("valid exact maximum", "💬 " + new string('a', 68), true);
foreach (var emoji in new[] { "💰", "🪙", "💴", "💵", "💶", "💷", "💸", "💳", "🧾", "💹", "📋", "🧑🏽‍💻", "🇩🇰", "1️⃣", "⚡" }) Subject($"extended Unicode emoji {emoji}", $"{emoji} update finance records", true);
foreach (var emoji in new[] { "‼️", "⁉️", "‼", "⁉", "➕", "#️⃣", "*️⃣" }) Subject($"punctuation and keycap emoji {emoji}", $"{emoji} update budget", true);
foreach (var symbol in new[] { "+", "+️", "∑", "♜", "$", "1", "#", "*" }) Subject($"ordinary symbol {symbol} is not emoji", $"{symbol} update budget", false, "Forbidden", "one Unicode emoji sequence");
Subject("text instead of emoji", "money update budget", false, "Forbidden", "one Unicode emoji sequence");
Subject("shortcode instead of emoji", ":moneybag: update budget", false, "Forbidden", "one Unicode emoji sequence");
Subject("multiple emoji", "💰💸 update budget", false, "Forbidden", "one Unicode emoji sequence");
Subject("reported screenshot regression", "📋 Update CHANGELOG for v10.0.10 with dependency and tooling updates", false, "Forbidden", "lowercase letter");
Subject("approved emoji with uppercase description", "💬 Update changelog", false, "Forbidden", "lowercase letter");
Subject("double separator", "💬  update changelog", false, "Forbidden", "exactly one ASCII space");
Subject("overlong subject", "💬 " + new string('a', 69), false, "Forbidden", "the maximum is 70");
Subject("unexpected conventional prefix", "💬 docs: update changelog", false, "Forbidden", "prefix is forbidden");
Subject("invalid conventional prefix", "🐛 feat: handle missing release tag", false, "Required", "Prefix 'feat:' is not allowed");
// New: line breaks, surrounding whitespace and a missing description.
Subject("two lines", "💬 update changelog\nsecond line", false, "Forbidden", "exactly one line");
Subject("trailing space", "💬 update changelog ", false, "Forbidden", "leading or trailing whitespace");
Subject("combo mode without prefix", "🐛 handle missing tag", false, "Required", "Combo mode requires");
Subject("subject keeps lowercase start for leading identifiers", "🧪 ValidateSkillTemplates coverage", false, "Forbidden", "Description must begin with a lowercase letter.");

// Representative suggestion-mode subjects across change categories, variation-selector max length, and non-plain-text rejection.
Subject("suggestion dependency upgrade", "⬆️ update Microsoft.Testing.Platform to 2.5.3", true);
Subject("suggestion dependency downgrade", "⬇️ downgrade Microsoft.EntityFrameworkCore to 10.0.0", true);
Subject("suggestion bug fix", "🐛 guard against null input in RequestParser", true);
Subject("suggestion documentation", "📝 document installation prerequisites in README.md", true);
Subject("suggestion refactoring", "♻️ extract InvoiceTotalCalculator from OrderService", true);
Subject("suggestion performance", "⚡️ pool ArrayBufferWriter in JsonStreamSerializer", true);
Subject("suggestion tests", "✅ add unit tests for OrderService discount edge cases", true);
Subject("suggestion ci config", "👷 cache NuGet packages in verify.yml workflow", true);
Subject("suggestion security fix", "🔒️ reject external redirect URLs in AuthController", true);
Subject("suggestion assets and branding", "🍱 refresh hero banner and icon branding assets", true);
Subject("suggestion obsolete removal", "🔥 remove obsolete LegacyXmlFormatter and registration", true);
Subject("suggestion configuration", "🔧 align timeout defaults in appsettings.Production.json", true);
Subject("suggestion new functionality", "✨ add HealthExportEndpoint for service diagnostics", true);
Subject("suggestion exact maximum with variation selector", "⬆️ " + new string('a', 68), true);
Subject("suggestion overlong with variation selector", "⬆️ " + new string('a', 69), false, "Forbidden", "the maximum is 70");
Subject("fenced suggestion is rejected", "```text\n⬆️ update Microsoft.Testing.Platform to 2.5.3\n```", false, "Forbidden", "exactly one line");
Subject("inline-code suggestion is rejected", "`⬆️ update Microsoft.Testing.Platform to 2.5.3`", false, "Forbidden", "one Unicode emoji sequence");
Subject("bulleted suggestion is rejected", "- ⬆️ update Microsoft.Testing.Platform to 2.5.3", false, "Forbidden", "one Unicode emoji sequence");
Subject("heading suggestion is rejected", "# ⬆️ update Microsoft.Testing.Platform to 2.5.3", false, "Forbidden", "one Unicode emoji sequence");

// Squash-summary lines: the subject shape, 72 characters, and a lowercase start unless the first word is a case-sensitive identifier.
Summary("valid multi-line summary with identifiers", ["✨ add validate-commit summary capability", "🧪 add ValidateSkillTemplates coverage", "📝 refresh README.md install steps", "🐛 handle OAuth callback failure", "💬 update CHANGELOG for v0.16.1", "⬆️ bump .NET SDK to 10.0.200"], true, "Forbidden", "\"LineCount\": 6", "\"MaxLength\": 72");
Summary("summary starts with type, filename and platform identifiers", ["🧪 ValidateSkillTemplates covers new contracts", "📝 README.md explains installation", "⬆️ .NET SDK moves to 11"], true);
Summary("summary prefix before leading identifier", ["📝 docs: README.md explains installation"], true, "Required");
Summary("summary exact maximum is 72", ["💬 " + new string('a', 70)], true);
Summary("joined lines in one --line are rejected", ["📝 clarify step 2\n♻️ consolidate scope rules"], false, "Forbidden", "Line 1: Line must be exactly one line.");
Summary("summary opt-in prefix", ["🐛 fix: handle missing release tag", "📝 docs: clarify step 2"], true, "Required", "\"LineCount\": 2");
Summary("overlong summary line", ["📝 clarify step 2", "💬 " + new string('a', 71)], false, "Forbidden", "Line 2: Line is 73 characters; the maximum is 72.");
Summary("capitalized plain word", ["📝 Update docs"], false, "Forbidden", "Line 1: Description must begin with a lowercase letter or a case-sensitive identifier");
Summary("capitalized plain word with trailing punctuation", ["📝 Update, simplify and document rules"], false, "Forbidden", "Line 1: Description must begin with a lowercase letter or a case-sensitive identifier");
Summary("bullet instead of emoji", ["📝 clarify step 2", "- add thing"], false, "Forbidden", "Line 2: Line must begin with one Unicode emoji sequence");
Summary("blank line inside summary", ["📝 clarify step 2", "", "♻️ consolidate scope rules"], false, "Forbidden", "Line 2: Line must use the exact form");
Summary("unexpected prefix in summary", ["📝 docs: clarify step 2"], false, "Forbidden", "Line 1: A conventional prefix is forbidden");
Summary("every failing line is reported", ["📝 Update docs", "♻️ consolidate scope rules", "add thing"], false, "Forbidden", "Line 1:", "Line 3:");

// Trailer cases carried over unchanged from the former PowerShell test-commit-trailers.ps1.
Trailer("clean message passes offline", "🐛 fix parser edge case\n\nPreserve empty trailing segments.", true);
Trailer("empty body passes offline", "", true);
Trailer("default forbids Claude trailer offline", "🐛 fix parser\n\nCo-Authored-By: Claude <noreply@anthropic.com>", false, expected: ["forbidden by default", "Claude"]);
Trailer("default forbids Copilot trailer offline", "🐛 fix parser\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", false, expected: ["forbidden by default", "Copilot"]);
Trailer("default forbids Freebuff trailer offline", "🐛 fix parser\n\nCo-Authored-By: Freebuff <noreply@freebuff.dev>", false, expected: ["forbidden by default", "Freebuff"]);
Trailer("default forbids even human trailer without explicit opt-in", "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>", false, expected: ["forbidden by default"]);
Trailer("opt-in allows verified noreply id User", "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>", true, true, "mock");
Trailer("opt-in allows verified noreply login User", "🐛 fix parser\n\nCo-authored-by: Jane Doe <janedoe@users.noreply.github.com>", true, true, "mock");
Trailer("opt-in allows verified public email User", "🐛 fix parser\n\nCo-authored-by: Jane Doe <jane@example.com>", true, true, "mock");
Trailer("opt-in rejects Copilot Bot trailer", "🐛 fix parser\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", false, true, "mock", "GitHub Bot", "@Copilot", "remove this trailer");
Trailer("opt-in rejects unmapped Claude trailer", "🐛 fix parser\n\nCo-Authored-By: Claude <noreply@anthropic.com>", false, true, "mock", "could not be deterministically resolved", "remove this trailer");
Trailer("opt-in rejects unmapped Freebuff trailer", "🐛 fix parser\n\nCo-Authored-By: Freebuff <noreply@freebuff.dev>", false, true, "mock", "could not be deterministically resolved", "remove this trailer");
Trailer("opt-in rejects Mannequin account", "🐛 fix parser\n\nCo-authored-by: Migrated <77777+migrated@users.noreply.github.com>", false, true, "mock", "GitHub Mannequin", "remove this trailer");
Trailer("opt-in rejects mismatched noreply id and login", "🐛 fix parser\n\nCo-authored-by: Jane <99999+janedoe@users.noreply.github.com>", false, true, "mock", "does not match", "remove this trailer");
Trailer("opt-in rejects non-matching public email", "🐛 fix parser\n\nCo-authored-by: Mismatch <mismatch@example.com>", false, true, "mock", "does not match the verified public email", "remove this trailer");
Trailer("opt-in rejects ambiguous email match", "🐛 fix parser\n\nCo-authored-by: Ambiguous <ambiguous@example.com>", false, true, "mock", "matched multiple GitHub accounts and is ambiguous", "remove this trailer");
Trailer("opt-in rejects malformed trailer", "🐛 fix parser\n\nCo-authored-by: Claude", false, true, "never", "Malformed Co-authored-by trailer");
Trailer("opt-in fails closed when gh fails", "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>", false, true, "failing", "could not be verified", "remove this trailer");
// New: gh missing from PATH, and one good plus one bad trailer in the same message.
Trailer("opt-in fails closed when gh is missing", "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>", false, true, "missing", "gh) is unavailable", "remove this trailer");
Trailer("one bad trailer fails the whole message", "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>\nCo-Authored-By: Claude <noreply@anthropic.com>", false, true, "mock", "could not be deterministically resolved");

// Command line: unknown options, missing values and conflicting sources fail before any work.
cases.Add(new("unknown command", ["lint"], false, ["Unknown command 'lint'"]));
cases.Add(new("unknown option", ["subject", "--subject", "💬 update", "--force"], false, ["Unknown option '--force'"]));
cases.Add(new("missing subject", ["subject"], false, ["Missing --subject"]));
cases.Add(new("missing summary lines", ["summary"], false, ["Missing --line"]));
cases.Add(new("bad prefix mode", ["subject", "--subject", "💬 update", "--prefix-mode", "Maybe"], false, ["Forbidden or Required"]));
cases.Add(new("message and commit together", ["trailers", "--message", "x", "--commit", "HEAD"], false, ["exactly one of --message or --commit"]));
cases.Add(new("option without value", ["trailers", "--message"], false, ["needs a value"]));

var results = new string?[cases.Count + 2];
Console.Error.WriteLine($"[START] +0.00s git-visual-commits tests ({cases.Count + 2} cases)");
try
{
    Directory.CreateDirectory(noGh);
    Directory.CreateDirectory(shim);
    foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(shim, Path.GetFileName(file)));
    var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
    File.Move(Path.Combine(shim, "git-visual-commits-tests" + extension), Path.Combine(shim, "gh" + extension));

    var selected = Enumerable.Range(0, cases.Count + 2).Where(index => args.Length == 1 || args.Skip(1).Any(filter => Name(index).Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
    var done = 0;
    await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = stop.Token }, async (index, token) =>
    {
        try
        {
            results[index] = index == cases.Count ? await CommitHeadAsync(token)
                : index == cases.Count + 1 ? await ObservabilityAsync(token)
                : await RunCaseAsync(cases[index], index, token);
        }
        catch (Exception exception)
        {
            results[index] = $"FAIL {Name(index)}: {exception.Message}";
        }

        Console.Error.WriteLine(FormattableString.Invariant($"[PROGRESS] +{watch.Elapsed.TotalSeconds:F2}s {Interlocked.Increment(ref done)}/{selected.Length} {results[index]}"));
    });

    var failed = selected.Where(index => results[index]?.StartsWith("PASS ", StringComparison.Ordinal) != true).ToArray();
    Console.Error.WriteLine(FormattableString.Invariant($"[{(failed.Length == 0 ? "COMPLETE" : "FAILED")}] +{watch.Elapsed.TotalSeconds:F2}s {selected.Length - failed.Length}/{selected.Length} cases"));
    foreach (var index in failed) Console.WriteLine(results[index] ?? $"FAIL {Name(index)}: did not run");
    if (failed.Length == 0) Console.WriteLine($"PASS git-visual-commits deterministic tests ({selected.Length} cases)");
    return failed.Length == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

string Name(int index) => index == cases.Count ? "commit HEAD clean and injected trailer"
    : index == cases.Count + 1 ? "trailers observability, heartbeats, timeout and progress file"
    : cases[index].Name;

async Task<string> RunCaseAsync(Case item, int index, CancellationToken token)
{
    var state = Path.Combine(root, "case-" + index);
    Directory.CreateDirectory(state);
    var result = await RunToolAsync(item.Arguments, state, item.Resolver, state, token);
    var calls = Path.Combine(state, "gh-calls.log");
    if (item.Resolver == "never" && File.Exists(calls)) return $"FAIL {item.Name}: gh was called: {File.ReadAllText(calls).Trim()}";
    if ((result.Code == 0) != item.Pass) return $"FAIL {item.Name}: expected pass={item.Pass}, exit {result.Code}. stdout: {result.Output.Trim()} stderr: {result.Error.Trim()}";
    if (item.Pass && JsonNode.Parse(result.Output)?["Valid"]?.GetValue<bool>() != true) return $"FAIL {item.Name}: stdout is not a valid result: {result.Output}";
    if (!item.Pass && result.Output.Length > 0) return $"FAIL {item.Name}: a failure wrote to stdout: {result.Output}";
    // A passing case states what its JSON result holds; a failing case states what stderr reports.
    var (stream, text) = item.Pass ? ("stdout", result.Output) : ("stderr", result.Error);
    var missing = item.Expected.FirstOrDefault(expected => !text.Contains(expected, StringComparison.OrdinalIgnoreCase));
    return missing is null ? $"PASS {item.Name}" : $"FAIL {item.Name}: {stream} lacks '{missing}': {text.Trim()}";
}

async Task<string> CommitHeadAsync(CancellationToken token)
{
    var repository = Path.Combine(root, "repository");
    Directory.CreateDirectory(repository);
    async Task Git(params string[] arguments)
    {
        var result = await RunAsync("git", arguments, repository, "never", repository, token);
        if (result.Code != 0) throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {result.Error}");
    }

    await Git("init", "-q");
    File.WriteAllText(Path.Combine(repository, "sample.txt"), "one");
    await Git("add", "sample.txt");
    await Git("commit", "-q", "-m", "📝 add sample file", "-m", "Keep commit body free of trailers.");
    // Run from another folder so that --repository-path must select the repository.
    var clean = await RunToolAsync(["trailers", "--commit", "HEAD", "--repository-path", repository], root, "never", repository, token);
    var json = clean.Code == 0 ? JsonNode.Parse(clean.Output) : null;
    if (json?["Valid"]?.GetValue<bool>() != true || json["TrailerCount"]?.GetValue<int>() != 0) return $"FAIL commit HEAD clean check: {clean.Output} {clean.Error}";

    File.WriteAllText(Path.Combine(repository, "sample.txt"), "two");
    await Git("add", "sample.txt");
    await Git("commit", "-q", "-m", "🐛 update sample file", "-m", "Injected trailer test.\n\nCo-Authored-By: Claude <noreply@anthropic.com>");
    var injected = await RunToolAsync(["trailers", "-Commit", "HEAD"], repository, "never", repository, token);
    if (injected.Code == 0 || !injected.Error.Contains("forbidden by default", StringComparison.Ordinal)) return $"FAIL commit HEAD injected trailer was not rejected: {injected.Output} {injected.Error}";

    var unknown = await RunToolAsync(["trailers", "--commit", "no-such-ref"], repository, "never", repository, token);
    return unknown.Code != 0 && unknown.Error.Contains("Failed to read commit message for 'no-such-ref'", StringComparison.Ordinal)
        ? "PASS commit HEAD clean and injected trailer"
        : $"FAIL an unknown commit was not reported: {unknown.Output} {unknown.Error}";
}

async Task<string> ObservabilityAsync(CancellationToken token)
{
    var state = Path.Combine(root, "observability");
    Directory.CreateDirectory(state);
    const string verifiedMessage = "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>";

    var progressPath = Path.Combine(state, "progress.json");
    var ok = await RunToolAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--progress-file", progressPath], state, "mock", state, token);
    if (ok.Code != 0) return $"FAIL trailers observability success exited {ok.Code}: {ok.Error}";
    if (JsonNode.Parse(ok.Output)?["Valid"]?.GetValue<bool>() != true) return $"FAIL trailers observability stdout: {ok.Output}";
    foreach (var marker in new[] { "[START]", "[PROGRESS]", "[COMPLETE]", "progressFile=" })
    {
        if (!ok.Error.Contains(marker, StringComparison.Ordinal)) return $"FAIL trailers stderr lacks {marker}: {ok.Error}";
    }
    if (ok.Error.Contains('\u001b')) return "FAIL trailers stderr contains ANSI escape sequences";
    var snapshot = JsonNode.Parse(File.ReadAllText(progressPath))!;
    if ((string?)snapshot["schema"] != "codebeltnet/agentic/progress/1" || (string?)snapshot["state"] != "succeeded" || snapshot["staleAfterUtc"] is not null || (int?)snapshot["counts"]?["completed"] != 1)
    {
        return $"FAIL trailers terminal progress snapshot: {snapshot}";
    }

    var quiet = await RunToolAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--quiet", "--progress-file", Path.Combine(state, "quiet.json")], state, "mock", state, token);
    if (quiet.Code != 0 || quiet.Output != ok.Output || quiet.Error.Contains("[START]") || quiet.Error.Contains("[PROGRESS]") || quiet.Error.Contains("[HEARTBEAT]") || !quiet.Error.Contains("[COMPLETE]"))
    {
        return $"FAIL trailers --quiet behavior: {quiet.Error}";
    }

    var failPath = Path.Combine(state, "failed.json");
    var failed = await RunToolAsync(["trailers", "--message", verifiedMessage, "--progress-file", failPath], state, "never", state, token);
    if (failed.Code == 0 || !failed.Error.Contains("forbidden by default") || !failed.Error.Contains("[FAILED]")) return $"FAIL trailers failure observability: {failed.Error}";
    if ((string?)JsonNode.Parse(File.ReadAllText(failPath))?["state"] != "failed") return $"FAIL trailers failure progress file: {File.ReadAllText(failPath)}";

    var foreign = Path.Combine(state, "foreign.json");
    File.WriteAllText(foreign, """{"mine":true}""");
    var foreignRun = await RunToolAsync(["trailers", "--message", verifiedMessage, "--progress-file", foreign], state, "never", state, token);
    if (foreignRun.Code == 0 || File.ReadAllText(foreign) != """{"mine":true}""") return $"FAIL foreign progress file was overwritten: {foreignRun.Error}";

    var slow = await RunToolAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--heartbeat-seconds", "1", "--progress-file", Path.Combine(state, "slow.json")], state, "slow", state, token);
    if (slow.Code != 0 || !slow.Error.Contains("[HEARTBEAT]")) return $"FAIL slow gh did not emit heartbeat: {slow.Error}";
    var noBeat = await RunToolAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--heartbeat-seconds", "1", "--no-heartbeat", "--progress-file", Path.Combine(state, "nobeat.json")], state, "slow", state, token);
    if (noBeat.Code != 0 || noBeat.Error.Contains("[HEARTBEAT]")) return $"FAIL --no-heartbeat still emitted heartbeat: {noBeat.Error}";

    var timeoutPath = Path.Combine(state, "timeout.json");
    var clock = Stopwatch.StartNew();
    var timedOut = await RunToolAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", timeoutPath], state, "hang", state, token);
    if (timedOut.Code == 0 || timedOut.Output.Length > 0 || clock.Elapsed >= TimeSpan.FromSeconds(12) || !timedOut.Error.Contains("[HEARTBEAT]") || !timedOut.Error.Contains("[FAILED]") || !timedOut.Error.Contains("timed out"))
    {
        return $"FAIL timeout observability ({clock.Elapsed}): exit={timedOut.Code} stdout={timedOut.Output} stderr={timedOut.Error}";
    }
    if ((string?)JsonNode.Parse(File.ReadAllText(timeoutPath))?["state"] != "failed") return $"FAIL timeout progress file: {File.ReadAllText(timeoutPath)}";

    return "PASS trailers observability, heartbeats, timeout and progress file";
}

Task<Git.Result> RunToolAsync(string[] arguments, string directory, string resolver, string state, CancellationToken token) =>
    RunAsync(dotnet, [app, "validate-commit", .. arguments], directory, resolver, state, token);

async Task<Git.Result> RunAsync(string executable, string[] arguments, string directory, string resolver, string state, CancellationToken token)
{
    var startInfo = Git.CreateStartInfo(executable, directory, arguments);
    // "missing" leaves only an empty folder on PATH, so gh cannot be found; every other case puts the fake gh first.
    // The tool itself starts through the full dotnet path, and a --message check never needs git.
    startInfo.Environment["PATH"] = resolver == "missing" ? noGh : shim + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
    startInfo.Environment["COMMIT_TEST_STATE"] = state;
    startInfo.Environment["COMMIT_TEST_RESOLVER"] = resolver;
    var config = Path.Combine(state, "gitconfig");
    File.WriteAllText(config, "[user]\n\tname = Test User\n\temail = test@example.com\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n[core]\n\tautocrlf = false\n");
    startInfo.Environment["GIT_CONFIG_GLOBAL"] = config;
    startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
    return await Git.RunProcessAsync(startInfo, token);
}

internal sealed record Case(string Name, string[] Arguments, bool Pass, string[] Expected, string Resolver = "never");

internal static class FakeGitHub
{
    // The same answers as the mock resolver in the former PowerShell test-commit-trailers.ps1.
    private static readonly Dictionary<string, string> Answers = new(StringComparer.Ordinal)
    {
        ["user/12345"] = """{"login":"janedoe","type":"User"}""",
        ["user/223556219"] = """{"login":"Copilot","type":"Bot"}""",
        ["user/99999"] = """{"login":"otheruser","type":"User"}""",
        ["user/77777"] = """{"login":"migrated","type":"Mannequin"}""",
        ["users/janedoe"] = """{"login":"janedoe","type":"User","email":"jane@example.com"}""",
        // Both candidates are valid Users with the searched email, so only the ambiguity check can reject them.
        ["users/a"] = """{"login":"a","type":"User","email":"ambiguous@example.com"}""",
        ["users/b"] = """{"login":"b","type":"User","email":"ambiguous@example.com"}""",
        ["users/mismatch"] = """{"login":"mismatch","type":"User","email":"different@example.com"}""",
        ["search/users?q=jane%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"janedoe"}]}""",
        ["search/users?q=mismatch%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"mismatch"}]}""",
        ["search/users?q=noreply%40anthropic.com%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=noreply%40freebuff.dev%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=ambiguous%40example.com%20in%3Aemail"] = """{"total_count":2,"items":[{"login":"a"},{"login":"b"}]}""",
    };

    public static int Run(string[] args)
    {
        var state = Environment.GetEnvironmentVariable("COMMIT_TEST_STATE")!;
        File.AppendAllText(Path.Combine(state, "gh-calls.log"), string.Join(' ', args) + Environment.NewLine);
        var resolver = Environment.GetEnvironmentVariable("COMMIT_TEST_RESOLVER");
        if (resolver == "failing")
        {
            Console.Error.WriteLine("gh: authentication required");
            return 1;
        }
        if (resolver == "slow") Thread.Sleep(2200);
        if (resolver == "hang") Thread.Sleep(20000);

        if (args is not ["api", "--method", "GET", var endpoint])
        {
            Console.Error.WriteLine($"unexpected gh call: {string.Join(' ', args)}");
            return 2;
        }

        if (Answers.TryGetValue(endpoint, out var answer))
        {
            Console.Out.WriteLine(answer);
            return 0;
        }

        Console.Error.WriteLine($"HTTP 404 Not Found for {endpoint}");
        return 1;
    }
}
