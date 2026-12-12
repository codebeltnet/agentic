using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.DotnetCsrun;

// Deterministic dotnet-csrun artifact logic: canonical identity, execution-pair generation, literal manifest extraction and
// encoding-preserving source region replacement. sample-tools.cs composes these into its command line; repository tests call
// them in-process, so there is exactly one implementation.
internal static class SampleArtifacts
{
    public static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string TestVerificationTemplate = """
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

    public static SampleIdentity ComputeIdentity(string manifestJson)
    {
        var parsed = JsonNode.Parse(manifestJson) as JsonObject
            ?? throw new InvalidDataException("Manifest JSON must be a JSON object.");
        if (parsed["source"] is not JsonValue sourceValue || !sourceValue.TryGetValue<string>(out var sourceText))
        {
            throw new InvalidDataException("A manifest source string is required for identity.");
        }

        var sorted = SortNode(parsed);
        var canonical = sorted!.ToJsonString(CompactJson);
        var pretty = sorted.ToJsonString(PrettyJson);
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

    public static ExecutionPair BuildExecutionPair(string manifestJson, string image, string? enginePath)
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
        var bodyPrefix = prefix + encoding + verifyLine + NormalizeLf(TestVerificationTemplate) + "\n" + NormalizeLf(engineSetup) + "\n";
        var bodySuffix = "\n" + NormalizeLf(engineCleanup) + "\n" + NormalizeLf(suffix);

        var native = "& {\n" + (bodyPrefix + NormalizeLf(nativeInvoke) + bodySuffix).TrimEnd() + "\n}\n";
        var docker = "& {\n" + (bodyPrefix + NormalizeLf(dockerInvoke) + bodySuffix).TrimEnd() + "\n}\n";

        return new ExecutionPair(identity.SourceSha256, identity.ManifestSha256, identity.ManifestJson, native, docker);
    }

    public static string ExtractWrapperManifest(string block)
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

    public static void ReplaceSourceRegion(string path, int start, string expectedSource, string replacementSource)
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
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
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

    internal static string ComputeUtf8Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

internal sealed record SampleIdentity(string Source, string SourceSha256, string ManifestSha256, string ManifestJson);
internal sealed record ExecutionPair(string SourceSha256, string ManifestSha256, string ManifestJson, string Native, string Docker);
