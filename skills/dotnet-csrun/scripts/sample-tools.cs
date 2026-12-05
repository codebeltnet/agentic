#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include ProgressFile.cs
#:include GitProcess.cs
#:include ExecutableResolver.cs
#:include windows-owned-process.cs

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;

// Artifact helpers for dotnet-csrun: canonical identity, execution-pair generation, literal manifest extraction,
// encoding-preserving source region replacement, and verified local engine resolution.
// stdout carries only the machine-readable result; progress, heartbeats, warnings and errors go to stderr.
const string usage = """
    sample-tools identity (--manifest-json <json> | --manifest-file <path>)
    sample-tools pair (--manifest-json <json> | --manifest-file <path>) --image <image> [--engine-path <path>]
    sample-tools extract-manifest (--block <text> | --block-file <path>)
    sample-tools replace-region --path <file> --start <int> (--expected-source <text> | --expected-file <path>) (--replacement-source <text> | --replacement-file <path>)
    sample-tools resolve-engine [--cache-directory <dir>] [--max-age-minutes <0-10080>] [--force-refresh] [--release-api-url <url>] [--timeout-seconds <1-300>]

    output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
    PowerShell-style option names such as -ManifestJson, -EnginePath and -CacheDirectory are accepted too.
    Exit codes: 0 done, 1 failed, 2 usage error.
    """;

const string csrunTestVerificationTemplate = """
    function Assert-CsrunTestOutput([string] $Output) {
        $lines = @($Output -split '\r?\n')
        $headers = @($lines | Where-Object { $_ -match '^Test run summary: Passed! - .+\)$' })
        if ($headers.Count -ne 1) { throw 'Expected exactly one completed xUnit test summary.' }
        $headerIndex = [Array]::IndexOf($lines, $headers[0])
        $summaryLines = @($lines | Select-Object -Skip ($headerIndex + 1) -First 4)
        $counts = @{}
        foreach ($line in $summaryLines) {
            if ($line -match '^\s*(total|failed|succeeded|skipped):\s*(\d+)\s*$') { $counts[$Matches[1]] = [int]$Matches[2] }
        }
        if ($counts.Count -ne 4) { throw 'The xUnit test summary counts are incomplete or ambiguous.' }
        $failed = $counts.failed
        $passed = $counts.succeeded
        $skipped = $counts.skipped
        $total = $counts.total
        if ($total -lt 1 -or $passed -lt 1 -or $failed -ne 0 -or $skipped -ne 0 -or $passed -ne $total) {
            throw 'Tests must execute at least once, all pass, and none fail or skip.'
        }
    }
    """;

string[] commands = ["identity", "pair", "extract-manifest", "replace-region", "resolve-engine"];
string[] valueOptions =
[
    "manifestjson", "manifestfile", "image", "enginepath",
    "block", "blockfile",
    "path", "start", "expectedsource", "expectedfile", "replacementsource", "replacementfile",
    "cachedirectory", "maxageminutes", "releaseapiurl", "timeoutseconds",
    "heartbeatseconds", "progressfile"
];
string[] switchOptions = ["forcerefresh", "quiet", "noheartbeat"];

var jsonPrettyOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    NewLine = "\n",
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};
var jsonCompactOptions = new JsonSerializerOptions
{
    WriteIndented = false,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

string command;
Dictionary<string, string> values;
HashSet<string> switches;
try
{
    command = args[0].ToLowerInvariant();
    if (!commands.Contains(command)) throw new ArgumentException($"Unknown command '{args[0]}'.");
    (values, switches) = Parse(args[1..]);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

Reporter? reporter = null;
try
{
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath);
    var progressPath = requestedProgressPath ?? (command == "resolve-engine"
        ? Path.Combine(Path.GetTempPath(), "dotnet-csrun", "progress", $"resolve-engine-{Guid.NewGuid():N}.json")
        : null);

    reporter = new Reporter(command, progressPath, heartbeat, quiet, noHeartbeat);

    switch (command)
    {
        case "identity":
        {
            var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
            var identity = ComputeIdentity(manifestJson);
            Console.Out.WriteLine(JsonSerializer.Serialize(identity, jsonPrettyOptions));
            reporter.Finish(true, $"manifestSha256={identity.ManifestSha256[..12]}");
            return 0;
        }
        case "pair":
        {
            var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
            var image = Single("image");
            if (string.IsNullOrWhiteSpace(image)) throw new UsageException("--image is required.");
            var pair = BuildExecutionPair(manifestJson, image, Single("enginepath"));
            Console.Out.WriteLine(JsonSerializer.Serialize(pair, jsonPrettyOptions));
            reporter.Finish(true, $"generated native and docker wrappers for {image}");
            return 0;
        }
        case "extract-manifest":
        {
            var block = ReadTextOption("block", "blockfile", "block");
            var extracted = ExtractWrapperManifest(block);
            Console.Out.Write(extracted);
            reporter.Finish(true, $"extracted manifest ({extracted.Length} chars)");
            return 0;
        }
        case "replace-region":
        {
            var path = Single("path");
            if (string.IsNullOrWhiteSpace(path)) throw new UsageException("--path is required.");
            var startText = Single("start");
            if (string.IsNullOrWhiteSpace(startText) || !int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                throw new UsageException("--start must be an integer.");
            var expected = ReadAllowEmptyOption("expectedsource", "expectedfile", "expected source");
            var replacement = ReadAllowEmptyOption("replacementsource", "replacementfile", "replacement source");
            ReplaceSourceRegion(path, start, expected, replacement);
            reporter.Finish(true, $"updated {Path.GetFullPath(path)}");
            return 0;
        }
        default: // resolve-engine
        {
            var cacheDir = Single("cachedirectory");
            var maxAge = Number("maxageminutes", 60, 0, 10080);
            var forceRefresh = switches.Contains("forcerefresh");
            var releaseApiUrl = Single("releaseapiurl") ?? "https://api.github.com/repos/codebeltnet/csrun/releases/latest";
            var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 30, 1, 300));
            var resolved = await ResolveEngineAsync(cacheDir, maxAge, forceRefresh, releaseApiUrl, timeout, reporter, stop.Token);
            Console.Out.WriteLine(JsonSerializer.Serialize(resolved, jsonPrettyOptions));
            reporter.Finish(true, $"source={resolved.Source} tag={resolved.Tag}");
            return 0;
        }
    }
}
catch (UsageException exception)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    reporter?.Finish(false, "cancelled before it finished");
    return 1;
}
catch (Exception exception)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine(exception.Message);
    return 1;
}
finally
{
    reporter?.Dispose();
}

SampleIdentity ComputeIdentity(string manifestJson)
{
    var parsed = JsonNode.Parse(manifestJson) as JsonObject
        ?? throw new InvalidDataException("Manifest JSON must be a JSON object.");
    if (parsed["source"] is not JsonValue sourceValue || !sourceValue.TryGetValue<string>(out var sourceText))
    {
        throw new InvalidDataException("A manifest source string is required for identity.");
    }

    var sorted = SortNode(parsed);
    var canonical = sorted!.ToJsonString(jsonCompactOptions);
    var pretty = sorted.ToJsonString(jsonPrettyOptions);
    return new SampleIdentity(
        Source: sourceText,
        SourceSha256: ComputeUtf8Sha256(sourceText),
        ManifestSha256: ComputeUtf8Sha256(canonical),
        ManifestJson: pretty);

    static JsonNode? SortNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var ordered = new JsonObject();
            foreach (var key in obj.Select(kvp => kvp.Key).OrderBy(k => k, StringComparer.Ordinal))
            {
                ordered[key] = SortNode(obj[key]);
            }
            return ordered;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(SortNode(item));
            return copy;
        }
        return node?.DeepClone();
    }
}

ExecutionPair BuildExecutionPair(string manifestJson, string image, string? enginePath)
{
    var identity = ComputeIdentity(manifestJson);
    using var doc = JsonDocument.Parse(identity.ManifestJson);
    var verifyTests = doc.RootElement.TryGetProperty("mode", out var modeProp)
        && string.Equals(modeProp.GetString(), "test", StringComparison.Ordinal);

    static string QuoteLiteral(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    var prefix = "#requires -Version 7.0\n$ErrorActionPreference = 'Stop'\n$PSNativeCommandUseErrorActionPreference = $false\n$manifest = @'\n"
        + identity.ManifestJson.Replace("\r\n", "\n") + "\n'@\n";
    const string suffix = """
        if ($process.ExitCode -ne 0) { throw "csrun execution failed with exit code $($process.ExitCode). $diagnostics" }
        if ($verifyTests) { Assert-CsrunTestOutput $output }
        """;

    var engineSetup = !string.IsNullOrWhiteSpace(enginePath)
        ? "$enginePath = " + QuoteLiteral(Path.GetFullPath(enginePath)) + "\nif (-not (Test-Path -LiteralPath $enginePath -PathType Leaf)) { throw 'csrun engine asset not found.' }"
        : """
        # Downloads and executes the latest stable csrun release with your permissions.
        # Source and release history: https://github.com/codebeltnet/csrun
        $engineDirectory = Join-Path ([IO.Path]::GetTempPath()) ('csrun-' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $engineDirectory
        $enginePath = Join-Path $engineDirectory 'csrun.ps1'
        $process = $null
        try {
            $release = Invoke-RestMethod 'https://api.github.com/repos/codebeltnet/csrun/releases/latest'
            $assets = @($release.assets | Where-Object name -CEQ 'csrun.ps1')
            if ($assets.Count -ne 1 -or $assets[0].digest -notmatch '^sha256:[0-9a-f]{64}$') {
                throw "csrun release $($release.tag_name) must publish one csrun.ps1 asset with a SHA-256 digest."
            }
            $asset = $assets[0]
            Invoke-WebRequest $asset.browser_download_url -OutFile $enginePath
            $actualHash = (Get-FileHash -LiteralPath $enginePath -Algorithm SHA256).Hash
            if ("sha256:$actualHash" -ne $asset.digest) { throw "csrun asset checksum mismatch: $actualHash" }
        """;

    const string nativeInvoke = """
        $startInfo = [Diagnostics.ProcessStartInfo]::new('pwsh')
        foreach ($argument in @('-NoProfile','-NonInteractive','-File')) { $startInfo.ArgumentList.Add($argument) }
        $startInfo.ArgumentList.Add($enginePath)
        $startInfo.ArgumentList.Add('-ManifestJson')
        $startInfo.ArgumentList.Add($manifest)
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.UseShellExecute = $false
        $process = [Diagnostics.Process]::new()
        $process.StartInfo = $startInfo
        if (-not $process.Start()) { throw 'Could not start csrun.' }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = $stdoutTask.GetAwaiter().GetResult()
        $diagnostics = $stderrTask.GetAwaiter().GetResult()
        Write-Output $output
        if ($diagnostics) { [Console]::Error.Write($diagnostics) }
        """;

    var dockerInvoke = """
        $enginePayload = [Convert]::ToBase64String([IO.File]::ReadAllBytes($enginePath))
        $containerInput = $enginePayload + "`n" + $manifest
        $command = '
        $ErrorActionPreference = "Stop"
        $enginePath = Join-Path ([IO.Path]::GetTempPath()) ("csrun-release-" + [guid]::NewGuid().ToString("N") + ".ps1")
        $engineBytes = [Convert]::FromBase64String([Console]::In.ReadLine())
        [IO.File]::WriteAllBytes($enginePath, $engineBytes)
        $manifest = [Console]::In.ReadToEnd()
        & $enginePath -ManifestJson $manifest
        exit $LASTEXITCODE
        '
        $output = (@($containerInput | & docker run --rm -i --entrypoint pwsh __IMAGE__ -NoProfile -NonInteractive -Command $command) -join [Environment]::NewLine)
        $process = [pscustomobject]@{ ExitCode = $LASTEXITCODE }
        $diagnostics = ''
        Write-Output $output
        """.Replace("__IMAGE__", QuoteLiteral(image), StringComparison.Ordinal);

    var engineCleanup = string.IsNullOrWhiteSpace(enginePath)
        ? """
        } catch {
            [Console]::Error.WriteLine("csrun diagnostics retained in: $engineDirectory")
            throw
        } finally {
            $resolvedTemp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
            $resolvedEngineDirectory = [IO.Path]::GetFullPath($engineDirectory)
            if ([IO.Path]::GetDirectoryName($resolvedEngineDirectory) -ne $resolvedTemp -or
                [IO.Path]::GetFileName($resolvedEngineDirectory) -cnotmatch '^csrun-[a-f0-9]{32}$') { throw 'Unsafe cleanup path.' }
            if ($process -and $process.ExitCode -eq 0) { Remove-Item -LiteralPath $resolvedEngineDirectory -Recurse -Force }
        }
        """
        : string.Empty;

    const string encoding = "$OutputEncoding = [Text.UTF8Encoding]::new($false)\n[Console]::OutputEncoding = $OutputEncoding\n";
    var verifyLine = "$verifyTests = $" + (verifyTests ? "true" : "false") + "\n";

    static string NormalizeLf(string text) => text.Replace("\r\n", "\n");
    var bodyPrefix = prefix + encoding + verifyLine + NormalizeLf(csrunTestVerificationTemplate) + "\n" + NormalizeLf(engineSetup) + "\n";
    var bodySuffix = "\n" + NormalizeLf(engineCleanup) + "\n" + NormalizeLf(suffix);

    var native = "& {\n" + (bodyPrefix + NormalizeLf(nativeInvoke) + bodySuffix).TrimEnd() + "\n}\n";
    var docker = "& {\n" + (bodyPrefix + NormalizeLf(dockerInvoke) + bodySuffix).TrimEnd() + "\n}\n";

    return new ExecutionPair(identity.SourceSha256, identity.ManifestSha256, identity.ManifestJson, native, docker);
}

static string ExtractWrapperManifest(string block)
{
    // Inspect only a literal $manifest assignment outside strings and comments; never evaluate PowerShell.
    var manifests = new List<string>();
    var i = 0;
    var n = block.Length;

    while (i < n)
    {
        var ch = block[i];

        // Block comment <# ... #>
        if (ch == '<' && i + 1 < n && block[i + 1] == '#')
        {
            var end = block.IndexOf("#>", i + 2, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("PowerShell block has syntax errors (unterminated block comment).");
            i = end + 2;
            continue;
        }

        // Line comment # ...
        if (ch == '#')
        {
            var nl = block.IndexOf('\n', i);
            i = nl < 0 ? n : nl + 1;
            continue;
        }

        // Here-string @' ... '@ or @" ... "@
        if (ch == '@' && i + 1 < n && (block[i + 1] == '\'' || block[i + 1] == '"'))
        {
            i = SkipHereString(block, i, block[i + 1], out _);
            continue;
        }

        // Single-quoted string '...'
        if (ch == '\'')
        {
            i = SkipSingleQuoted(block, i, out _);
            continue;
        }

        // Double-quoted string "..."
        if (ch == '"')
        {
            i = SkipDoubleQuoted(block, i);
            continue;
        }

        // Check for $manifest = ...
        if (ch == '$' && MatchesVariable(block, i, "manifest"))
        {
            var cursor = i + "$manifest".Length;
            while (cursor < n && (block[cursor] == ' ' || block[cursor] == '\t')) cursor++;
            if (cursor < n && block[cursor] == '=' && (cursor + 1 >= n || block[cursor + 1] != '='))
            {
                cursor++;
                while (cursor < n && (block[cursor] == ' ' || block[cursor] == '\t')) cursor++;
                string literalValue;
                if (cursor + 1 < n && block[cursor] == '@' && block[cursor + 1] == '\'')
                {
                    cursor = SkipHereString(block, cursor, '\'', out literalValue);
                }
                else if (cursor < n && block[cursor] == '\'')
                {
                    cursor = SkipSingleQuoted(block, cursor, out literalValue);
                }
                else
                {
                    throw new InvalidDataException("Manifest must be a single string literal; no expressions are evaluated.");
                }

                // After the string literal, only horizontal whitespace, comment, newline, semicolon, or closing brace may appear.
                while (cursor < n && (block[cursor] == ' ' || block[cursor] == '\t')) cursor++;
                if (cursor < n && block[cursor] is not ('\r' or '\n' or ';' or '}' or '#'))
                {
                    throw new InvalidDataException("Manifest must be a single string literal; no expressions are evaluated.");
                }

                manifests.Add(literalValue);
                i = cursor;
                continue;
            }
        }

        i++;
    }

    if (manifests.Count != 1)
    {
        throw new InvalidDataException("Expected one literal manifest assignment; inspect other wrapper formats manually.");
    }
    return manifests[0];

    static bool MatchesVariable(string text, int index, string name)
    {
        var start = index + 1;
        if (start + name.Length > text.Length) return false;
        if (!text.AsSpan(start, name.Length).Equals(name.AsSpan(), StringComparison.Ordinal)) return false;
        var after = start + name.Length;
        return after >= text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_');
    }

    static int SkipSingleQuoted(string text, int start, out string value)
    {
        var sb = new StringBuilder();
        var pos = start + 1;
        while (pos < text.Length)
        {
            if (text[pos] == '\'')
            {
                if (pos + 1 < text.Length && text[pos + 1] == '\'')
                {
                    sb.Append('\'');
                    pos += 2;
                    continue;
                }
                value = sb.ToString();
                return pos + 1;
            }
            sb.Append(text[pos++]);
        }
        throw new InvalidDataException("PowerShell block has syntax errors (unterminated single-quoted string).");
    }

    static int SkipDoubleQuoted(string text, int start)
    {
        var pos = start + 1;
        while (pos < text.Length)
        {
            if (text[pos] == '`')
            {
                pos += 2;
                continue;
            }
            if (text[pos] == '"') return pos + 1;
            pos++;
        }
        throw new InvalidDataException("PowerShell block has syntax errors (unterminated double-quoted string).");
    }

    static int SkipHereString(string text, int start, char quote, out string value)
    {
        var pos = start + 2;
        while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++;
        if (pos < text.Length && text[pos] == '\r') pos++;
        if (pos >= text.Length || text[pos] != '\n')
        {
            throw new InvalidDataException("PowerShell block has syntax errors (invalid here-string opener).");
        }
        pos++;
        var contentStart = pos;
        var terminator = $"{quote}@";
        while (pos < text.Length)
        {
            var lineEnd = text.IndexOf('\n', pos);
            var nextPos = lineEnd < 0 ? text.Length : lineEnd + 1;
            var lineLen = (lineEnd < 0 ? text.Length : lineEnd) - pos;
            if (lineLen > 0 && text[pos + lineLen - 1] == '\r') lineLen--;
            if (lineLen == 2 && text[pos] == quote && text[pos + 1] == '@')
            {
                var contentEnd = pos;
                if (contentEnd > contentStart && text[contentEnd - 1] == '\n') contentEnd--;
                if (contentEnd > contentStart && text[contentEnd - 1] == '\r') contentEnd--;
                value = text[contentStart..contentEnd];
                return pos + 2;
            }
            pos = nextPos;
        }
        throw new InvalidDataException($"PowerShell block has syntax errors (unterminated {terminator} here-string).");
    }
}

static void ReplaceSourceRegion(string path, int start, string expectedSource, string replacementSource)
{
    var full = Path.GetFullPath(path);
    var bytes = File.ReadAllBytes(full);
    string text;
    Encoding encoding;
    using (var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true))
    {
        text = reader.ReadToEnd();
        encoding = reader.CurrentEncoding;
    }

    if (start < 0 || start + expectedSource.Length > text.Length
        || !string.Equals(text.Substring(start, expectedSource.Length), expectedSource, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Source region changed; inspect again before repair.");
    }

    var hasCrlf = text.Contains("\r\n", StringComparison.Ordinal);
    var newline = hasCrlf ? "\r\n" : "\n";
    if (hasCrlf && text.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Mixed line endings require an explicit localized edit.");
    }

    var replacement = replacementSource.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
    var updated = string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(start + expectedSource.Length));
    var preamble = encoding.GetPreamble();
    var hasPreamble = preamble.Length > 0 && bytes.Length >= preamble.Length
        && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble);

    var roundTripBody = encoding.GetBytes(text);
    var roundTrip = hasPreamble ? Concat(preamble, roundTripBody) : roundTripBody;
    if (!bytes.AsSpan().SequenceEqual(roundTrip))
    {
        throw new InvalidOperationException("Encoding is not losslessly supported.");
    }

    var outputBody = encoding.GetBytes(updated);
    var output = hasPreamble ? Concat(preamble, outputBody) : outputBody;

    var dir = Path.GetDirectoryName(full)!;
    var tempPath = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
    try
    {
        File.WriteAllBytes(tempPath, output);
        File.Move(tempPath, full, overwrite: true);
    }
    catch
    {
        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        throw;
    }

    static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }
}

async Task<ResolvedEngine> ResolveEngineAsync(
    string? cacheDirectory,
    int maxAgeMinutes,
    bool forceRefresh,
    string releaseApiUrl,
    TimeSpan timeout,
    Reporter progress,
    CancellationToken token)
{
    if (string.IsNullOrWhiteSpace(cacheDirectory))
    {
        var envDir = Environment.GetEnvironmentVariable("CSRUN_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            cacheDirectory = envDir;
        }
        else if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) throw new InvalidOperationException("LocalApplicationData is unavailable for the csrun engine cache.");
            cacheDirectory = Path.Combine(localAppData, "codebeltnet", "csrun-cache");
        }
        else
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(home)) throw new InvalidOperationException("HOME is unavailable for the csrun engine cache.");
            cacheDirectory = Path.Combine(home, ".cache", "codebeltnet", "csrun-cache");
        }
    }

    if (!Path.IsPathFullyQualified(cacheDirectory))
    {
        throw new InvalidOperationException($"csrun engine cache directory must be an absolute path: {cacheDirectory}");
    }
    cacheDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));

    progress.Phase("verifying private cache directory");
    await EnsureAndValidatePrivateCacheDirectoryAsync(cacheDirectory, token);

    var scriptPath = Path.Combine(cacheDirectory, "csrun.ps1");
    var metaPath = Path.Combine(cacheDirectory, "engine.json");
    var lockPath = Path.Combine(cacheDirectory, "engine.lock");
    var utf8NoBom = new UTF8Encoding(false);

    FileStream? lockStream = null;
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    while (lockStream is null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"Timed out waiting for csrun engine cache lock: {lockPath}");
            }
            await Task.Delay(100, token);
        }
    }

    string? tmpScript = null;
    try
    {
        SetPrivateFilePermissions(lockPath);
        var now = DateTimeOffset.UtcNow;
        var cached = await ReadVerifiedCacheAsync(scriptPath, metaPath, token);
        if (cached is not null && !forceRefresh && maxAgeMinutes > 0 && (now - cached.FetchedUtc).TotalMinutes < maxAgeMinutes)
        {
            return new ResolvedEngine(cached.Path, cached.Tag, cached.Sha256, cached.FetchedUtc.ToUniversalTime().ToString("O"), "Cache");
        }

        using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-csrun/1.0");

        progress.Phase("checking csrun release metadata");
        using var request = new HttpRequestMessage(HttpMethod.Get, releaseApiUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (cached is not null && !string.IsNullOrWhiteSpace(cached.ETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(timeout);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s requesting {releaseApiUrl}.");
        }

        using (response)
        {
            var statusCode = (int)response.StatusCode;
            var responseEtag = response.Headers.ETag?.ToString();
            if (responseEtag is null && response.Headers.TryGetValues("ETag", out var etagValues))
            {
                responseEtag = etagValues.FirstOrDefault();
            }

            if (statusCode == 304)
            {
                if (cached is null) throw new InvalidOperationException("Received HTTP 304 Not Modified without a verified cached csrun engine.");
                var effectiveEtag = !string.IsNullOrWhiteSpace(responseEtag) ? responseEtag : cached.ETag;
                WriteCacheMetadata(cacheDirectory, metaPath, cached.Tag, cached.Sha256, effectiveEtag, cached.DownloadUrl, now, utf8NoBom);
                var reverified = ComputeFileSha256(scriptPath);
                if (!string.Equals(reverified, cached.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Cached csrun engine checksum changed unexpectedly: {reverified}");
                }
                return new ResolvedEngine(scriptPath, cached.Tag, reverified.ToUpperInvariant(), now.ToString("O"), "NotModified");
            }

            if (statusCode is 403 or 429)
            {
                if (cached is not null)
                {
                    progress.Warning($"GitHub API returned HTTP {statusCode} while checking csrun releases; reusing locally verified cached engine {cached.Tag} (SHA256 {cached.Sha256}, fetched {cached.FetchedUtc.ToUniversalTime():O}).");
                    return new ResolvedEngine(cached.Path, cached.Tag, cached.Sha256, cached.FetchedUtc.ToUniversalTime().ToString("O"), "StaleCacheFallback");
                }
                throw new InvalidOperationException($"GitHub API returned HTTP {statusCode} while resolving csrun release and no verified cached engine is available.");
            }

            if (statusCode != 200)
            {
                throw new InvalidOperationException($"Failed to resolve csrun release from {releaseApiUrl} (HTTP {statusCode}).");
            }

            var body = await response.Content.ReadAsStringAsync(linked.Token);
            using var releaseDoc = JsonDocument.Parse(body);
            var release = releaseDoc.RootElement;
            var tagName = release.GetProperty("tag_name").GetString() ?? string.Empty;
            var matchingAssets = release.GetProperty("assets").EnumerateArray()
                .Where(a => a.TryGetProperty("name", out var n) && string.Equals(n.GetString(), "csrun.ps1", StringComparison.Ordinal))
                .ToList();
            if (matchingAssets.Count != 1
                || !matchingAssets[0].TryGetProperty("digest", out var digestProp)
                || !Regex.IsMatch(digestProp.GetString() ?? string.Empty, @"^sha256:[0-9a-f]{64}$"))
            {
                throw new InvalidOperationException($"csrun release {tagName} must publish one csrun.ps1 asset with a SHA-256 digest.");
            }

            var asset = matchingAssets[0];
            var digest = digestProp.GetString()!;
            var expectedSha = digest[7..].ToUpperInvariant();
            var downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;

            if (cached is null || !string.Equals(cached.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                progress.Phase($"downloading csrun.ps1 ({tagName})");
                tmpScript = Path.Combine(cacheDirectory, $"csrun-{Guid.NewGuid():N}.tmp");
                using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                dlCts.CancelAfter(timeout);
                using var dlResponse = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, dlCts.Token);
                dlResponse.EnsureSuccessStatusCode();
                var payload = await dlResponse.Content.ReadAsByteArrayAsync(dlCts.Token);
                await File.WriteAllBytesAsync(tmpScript, payload, dlCts.Token);
                var actualHash = ComputeFileSha256(tmpScript);
                if (!string.Equals($"sha256:{actualHash.ToLowerInvariant()}", digest, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"csrun asset checksum mismatch: {actualHash}");
                }
                SetPrivateFilePermissions(tmpScript);
                File.Move(tmpScript, scriptPath, overwrite: true);
                tmpScript = null;
            }

            WriteCacheMetadata(cacheDirectory, metaPath, tagName, expectedSha, responseEtag, downloadUrl, now, utf8NoBom);
            return new ResolvedEngine(scriptPath, tagName, expectedSha, now.ToString("O"), "GitHub");
        }
    }
    finally
    {
        if (tmpScript is not null && File.Exists(tmpScript))
        {
            try { File.Delete(tmpScript); } catch { }
        }
        lockStream.Dispose();
    }
}

static void WriteCacheMetadata(string cacheDirectory, string metaPath, string tag, string sha256, string? etag, string? downloadUrl, DateTimeOffset fetchedUtc, UTF8Encoding utf8NoBom)
{
    var tmpMeta = Path.Combine(cacheDirectory, $"engine-{Guid.NewGuid():N}.tmp");
    try
    {
        var payload = JsonSerializer.Serialize(new
        {
            tag,
            sha256 = sha256.ToUpperInvariant(),
            etag,
            downloadUrl,
            fetchedUtc = fetchedUtc.ToUniversalTime().ToString("O"),
        });
        File.WriteAllText(tmpMeta, payload, utf8NoBom);
        SetPrivateFilePermissions(tmpMeta);
        File.Move(tmpMeta, metaPath, overwrite: true);
    }
    finally
    {
        if (File.Exists(tmpMeta))
        {
            try { File.Delete(tmpMeta); } catch { }
        }
    }
}

static async Task<CachedEngine?> ReadVerifiedCacheAsync(string scriptPath, string metaPath, CancellationToken token)
{
    if (!await TestPrivateCachePathAsync(scriptPath, isDirectory: false, token) || !await TestPrivateCachePathAsync(metaPath, isDirectory: false, token)) return null;
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
        var root = doc.RootElement;
        if (!root.TryGetProperty("sha256", out var shaProp)
            || !root.TryGetProperty("fetchedUtc", out var fetchedProp)
            || !root.TryGetProperty("tag", out var tagProp))
        {
            return null;
        }
        var expectedSha = shaProp.GetString() ?? string.Empty;
        if (!Regex.IsMatch(expectedSha, @"^[0-9A-Fa-f]{64}$")) return null;
        var fetched = DateTimeOffset.Parse(fetchedProp.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var actualSha = ComputeFileSha256(scriptPath);
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase)) return null;
        return new CachedEngine(
            Path: scriptPath,
            Tag: tagProp.GetString() ?? string.Empty,
            Sha256: actualSha.ToUpperInvariant(),
            ETag: root.TryGetProperty("etag", out var etagProp) ? etagProp.GetString() : null,
            DownloadUrl: root.TryGetProperty("downloadUrl", out var urlProp) ? urlProp.GetString() : null,
            FetchedUtc: fetched);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
        throw;
    }
    catch
    {
        return null;
    }
}

static async Task EnsureAndValidatePrivateCacheDirectoryAsync(string cacheDirectory, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    if (!Directory.Exists(cacheDirectory) && !File.Exists(cacheDirectory))
    {
        if (OperatingSystem.IsWindows())
        {
            CreatePrivateWindowsDirectory(cacheDirectory);
        }
        else
        {
            Directory.CreateDirectory(cacheDirectory);
            File.SetUnixFileMode(cacheDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    if (!await TestPrivateCachePathAsync(cacheDirectory, isDirectory: true, token))
    {
        throw new InvalidOperationException($"csrun engine cache directory failed ownership, ACL, or symlink checks: {cacheDirectory}");
    }
}

static void SetPrivateFilePermissions(string path)
{
    if (OperatingSystem.IsWindows())
    {
        SetPrivateWindowsFileAcl(path);
    }
    else
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}

static async Task<bool> TestPrivateCachePathAsync(string path, bool isDirectory, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
    if (!info.Exists) return false;
    if ((info.Attributes & FileAttributes.Directory) != 0 != isDirectory) return false;
    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return false;

    if (OperatingSystem.IsWindows())
    {
        try { return TestPrivateWindowsAcl(path, isDirectory); }
        catch { return false; }
    }

    return await TestPrivateUnixPathAsync(path, isDirectory, token);
}

[SupportedOSPlatform("windows")]
static HashSet<string> GetWindowsTrustedSids(out string currentOwner)
{
    currentOwner = WindowsIdentity.GetCurrent().User?.Value
        ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
    return new HashSet<string>(
    [
        currentOwner,
        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
    ], StringComparer.OrdinalIgnoreCase);
}

[SupportedOSPlatform("windows")]
static void CreatePrivateWindowsDirectory(string cacheDirectory)
{
    var parent = Path.GetDirectoryName(cacheDirectory);
    if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
    {
        Directory.CreateDirectory(parent);
    }
    var trusted = GetWindowsTrustedSids(out _);
    var ds = new DirectorySecurity();
    ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
    foreach (var sidValue in trusted)
    {
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
    }
    FileSystemAclExtensions.CreateDirectory(ds, cacheDirectory);
}

[SupportedOSPlatform("windows")]
static void SetPrivateWindowsFileAcl(string path)
{
    var trusted = GetWindowsTrustedSids(out _);
    var fs = new FileSecurity();
    fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    foreach (var sidValue in trusted)
    {
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, AccessControlType.Allow));
    }
    new FileInfo(path).SetAccessControl(fs);
}

[SupportedOSPlatform("windows")]
static bool TestPrivateWindowsAcl(string path, bool isDirectory)
{
    var trusted = GetWindowsTrustedSids(out var currentOwner);
    const long writeMask =
        (long)(FileSystemRights.WriteData |
               FileSystemRights.AppendData |
               FileSystemRights.WriteExtendedAttributes |
               FileSystemRights.DeleteSubdirectoriesAndFiles |
               FileSystemRights.WriteAttributes |
               FileSystemRights.Delete |
               FileSystemRights.ChangePermissions |
               FileSystemRights.TakeOwnership)
        | 0x10000000L | 0x40000000L;

    FileSystemSecurity acl = isDirectory
        ? new DirectoryInfo(path).GetAccessControl()
        : new FileInfo(path).GetAccessControl();
    var owner = acl.GetOwner(typeof(SecurityIdentifier))?.Value;
    if (!string.Equals(owner, currentOwner, StringComparison.OrdinalIgnoreCase)) return false;

    foreach (FileSystemAccessRule rule in acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
    {
        if (rule.AccessControlType != AccessControlType.Allow) continue;
        var sid = rule.IdentityReference.Value;
        if (trusted.Contains(sid)) continue;
        if (string.Equals(sid, "S-1-3-0", StringComparison.OrdinalIgnoreCase) && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
        if (((long)rule.FileSystemRights & writeMask) != 0) return false;
    }
    return true;
}

static async Task<bool> TestPrivateUnixPathAsync(string path, bool isDirectory, CancellationToken token)
{
    var uid = await RunProbeAsync("id", ["-u"], token);
    if (string.IsNullOrWhiteSpace(uid)) return false;
    string[] statArgs = OperatingSystem.IsMacOS() ? ["-f", "%u %l %p", path] : ["-c", "%u %h %f", "--", path];
    var meta = await RunProbeAsync("stat", statArgs, token);
    if (meta is null) return false;
    var match = Regex.Match(meta, @"\A(\d+) (\d+) ([0-9a-fA-F]+)\z");
    if (!match.Success) return false;
    var owner = match.Groups[1].Value;
    var links = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
    var mode = Convert.ToInt32(match.Groups[3].Value, OperatingSystem.IsMacOS() ? 8 : 16);
    return string.Equals(owner, uid, StringComparison.Ordinal)
        && (mode & 63) == 0
        && (isDirectory || ((mode & 0xF000) == 0x8000 && links == 1));

    static async Task<string?> RunProbeAsync(string exe, string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        probeCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var startInfo = Git.CreateStartInfo(exe, Path.GetTempPath(), args);
            var result = await Git.RunProcessAsync(startInfo, probeCts.Token);
            return result.Code == 0 ? result.Output.Trim() : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

static string ComputeUtf8Sha256(string text) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

static string ComputeFileSha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

string ReadTextOption(string inlineName, string fileName, string label)
{
    var inline = Single(inlineName);
    var file = Single(fileName);
    if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
    if (file is not null) return File.ReadAllText(file);
    if (string.IsNullOrWhiteSpace(inline)) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
    return inline;
}

string ReadAllowEmptyOption(string inlineName, string fileName, string label)
{
    var inline = Single(inlineName);
    var file = Single(fileName);
    if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
    if (file is not null) return File.ReadAllText(file);
    if (inline is null) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
    return inline;
}

string? Single(string name) => values.TryGetValue(name, out var value) ? value : null;

int Number(string name, int fallback, int minimum, int maximum)
{
    var text = Single(name);
    if (text is null) return fallback;
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
}

void ValidateProgressPath(string requested)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    foreach (var opt in new[] { "path", "manifestfile", "blockfile", "expectedfile", "replacementfile", "enginepath" })
    {
        if (Single(opt) is { } target && !string.IsNullOrWhiteSpace(target) && string.Equals(full, NormalizePath(target), comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps --{opt} '{NormalizePath(target)}'. Choose a separate --progress-file path; nothing was written.");
        }
    }
    if (Single("cachedirectory") is { } cacheDir && !string.IsNullOrWhiteSpace(cacheDir))
    {
        var fullCache = NormalizePath(cacheDir);
        var prefix = fullCache.EndsWith(Path.DirectorySeparatorChar) ? fullCache : fullCache + Path.DirectorySeparatorChar;
        if (full.Equals(fullCache, comparison) || full.StartsWith(prefix, comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps --cache-directory '{fullCache}'. Choose a separate --progress-file path; nothing was written.");
        }
    }
    if (!IsReplaceableProgressFile(full))
    {
        throw new UsageException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
    }

    static string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

    static bool IsReplaceableProgressFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return true;
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == ProgressFile.Schema;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

(Dictionary<string, string>, HashSet<string>) Parse(string[] arguments)
{
    var found = new Dictionary<string, string>(StringComparer.Ordinal);
    var flags = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var argument = arguments[index];
        if (!argument.StartsWith('-') || argument.Length == 1)
        {
            throw new ArgumentException($"Unexpected positional argument '{argument}'.");
        }
        var name = argument.TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        if (switchOptions.Contains(name))
        {
            flags.Add(name);
        }
        else if (valueOptions.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{argument} needs a value.");
            if (found.ContainsKey(name)) throw new ArgumentException($"--{name} was given more than once.");
            found[name] = arguments[++index];
        }
        else
        {
            throw new ArgumentException($"Unknown option '{argument}'.");
        }
    }
    return (found, flags);
}

internal sealed record SampleIdentity(string Source, string SourceSha256, string ManifestSha256, string ManifestJson);
internal sealed record ExecutionPair(string SourceSha256, string ManifestSha256, string ManifestJson, string Native, string Docker);
internal sealed record ResolvedEngine(string Path, string Tag, string Sha256, string FetchedUtc, string Source);
internal sealed record CachedEngine(string Path, string Tag, string Sha256, string? ETag, string? DownloadUrl, DateTimeOffset FetchedUtc);
internal sealed class UsageException(string message) : ArgumentException(message);

internal sealed class Reporter : IDisposable
{
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private double lastLine;
    private bool finished;

    public Reporter(string command, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, $"dotnet-csrun:sample-tools:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Phase(string name)
    {
        lock (gate)
        {
            current = name;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    public void Warning(string message)
    {
        lock (gate) Write("WARNING", message);
    }

    public void Finish(bool succeeded, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            file?.Terminal(succeeded ? "succeeded" : "failed", new ProgressCounts(1, succeeded ? 1 : 0, succeeded ? 0 : 1, 0, 0), summary, new { succeeded, summary });
            Write(succeeded ? "COMPLETE" : "FAILED", summary);
        }
    }

    public void Dispose() => timer.Dispose();

    private void Beat(TimeSpan interval)
    {
        lock (gate)
        {
            if (finished) return;
            Publish("heartbeat");
            if (!quiet && !noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                Write("HEARTBEAT", $"still {current}");
            }
        }
    }

    private void Publish(string lastEvent) =>
        file?.Running(new ProgressCounts(1, 0, 0, 1, 0), [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds, 1), null)], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s sample-tools {command} | {message}"));
    }
}
