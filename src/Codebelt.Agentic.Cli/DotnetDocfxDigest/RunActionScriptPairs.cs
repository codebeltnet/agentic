using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record RunActionScriptPair(string Native, string Docker);

/// <summary>
/// Generates the Native and Docker run scripts for pinned repository tests and blocking hosts (formerly
/// <c>integration-example.ps1</c>). Artifact generation only: nothing is downloaded, built or executed here.
/// The scripts are PowerShell because a documentation reader pastes them into a terminal (exception X6);
/// output uses LF line endings, which is what every consumer hashes and executes after normalization.
/// </summary>
internal static class DocfxRunActionScriptPairs
{
    public const string ManagedApplicationRepository = "codebeltnet/xunit";
    public const string ManagedApplicationCommit = "84b13767cb9484f8f3a36a71875662edfdb3e511";
    public const string ManagedApplicationProject = "test/Codebelt.Extensions.Xunit.Hosting.FunctionalTests/Codebelt.Extensions.Xunit.Hosting.FunctionalTests.csproj";
    public const string ManagedApplicationTest = "Codebelt.Extensions.Xunit.Hosting.BootstrapperMinimalWorkerApplicationTestTest.ShouldBootstrapMinimalWorkerProgram";
    public const string ManagedApplicationFramework = "net11.0";
    public const string ManagedApplicationImage = "mcr.microsoft.com/dotnet/sdk:11.0";

    private static readonly string RepositoryTemplate = Lf("""
        & {
        #requires -Version 7.0
            $ErrorActionPreference = 'Stop'
            $PSNativeCommandUseErrorActionPreference = $false
            # Executes trusted repository build tasks and NuGet packages with your permissions.
            # Review the pinned source before running; a container is not a security sandbox.
            __PREREQUISITE__
            $work = Join-Path ([IO.Path]::GetTempPath()) ('dx-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
            $null = New-Item -ItemType Directory -Path $work
            try {
                $commit = '__COMMIT__'
                Invoke-WebRequest "https://codeload.github.com/__REPOSITORY__/zip/$commit" -OutFile "$work/source.zip"
                Expand-Archive -LiteralPath "$work/source.zip" -DestinationPath "$work/extracted"
                Move-Item -LiteralPath "$work/extracted/__ARCHIVE__-$commit" -Destination "$work/repo"
                $project = '__PROJECT__'
                $test = '__TEST__'
                __EXECUTE__
                $code = $LASTEXITCODE
                if ($code -ne 0) { throw "Repository test failed with exit code $code. See $work/run.log" }
                # Require exactly the original test, executed and passing, with no runner errors.
                [xml] $report = Get-Content -LiteralPath "$work/results/result.xml" -Raw
                $tests = @($report.SelectNodes('/assemblies/assembly/collection/test'))
                $assemblies = @($report.SelectNodes('/assemblies/assembly'))
                if ($assemblies.Count -ne 1 -or $assemblies[0].total -ne '1' -or $assemblies[0].passed -ne '1' -or
                    $assemblies[0].errors -ne '0' -or $tests.Count -ne 1 -or $tests[0].name -cne $test -or $tests[0].result -cne 'Pass') {
                    throw "Expected exactly one passing $test; inspect $work/results/result.xml"
                }
                Write-Host "Verified: $test (1 executed, 1 passed)."
            }
            catch {
                # Preserve diagnostics outside the repository even though downloaded source is cleaned.
                $diagnostics = "$work-diagnostics"
                $null = New-Item -ItemType Directory -Path $diagnostics -Force
                foreach ($name in @('run.log', 'results')) {
                    if (Test-Path -LiteralPath "$work/$name") { Copy-Item -LiteralPath "$work/$name" -Destination $diagnostics -Recurse }
                }
                Write-Warning "Execution not verified. Diagnostics: $diagnostics"
                throw
            }
            finally {
                $resolved = [IO.Path]::GetFullPath($work)
                $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('/','\') + [IO.Path]::DirectorySeparatorChar
                if (-not $resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe cleanup path.' }
                Remove-Item -LiteralPath $resolved -Recurse -Force
            }
        }
        """);

    private static readonly string RepositoryNativeExecute = Lf("""
        Push-Location "$work/repo"
                try {
                    dotnet run --disable-build-servers --project $project --framework __FRAMEWORK__ -p:SkipSignAssembly=true -- --filter-method $test --report-xunit-xml --report-xunit-xml-filename result.xml --results-directory "$work/results" 2>&1 | Tee-Object -FilePath "$work/run.log"
                }
                finally { Pop-Location }
        """);

    private static readonly string RepositoryDockerExecute = Lf("""
        $dockerUser = @()
                if ($IsLinux) {
                    # Keep bind-mounted build output removable by the host user.
                    $hostUid = id -u
                    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve host UID.' }
                    $hostGid = id -g
                    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve host GID.' }
                    $dockerUser = @('--user', "${hostUid}:${hostGid}")
                }
                # Let Docker's init reap orphaned build processes and keep build servers disposable.
                docker run --rm --init @dockerUser --env HOME=/tmp --env DOTNET_CLI_HOME=/tmp --env DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false --env MSBUILDDISABLENODEREUSE=1 --mount "type=bind,source=$work,target=/work" --workdir /work/repo __IMAGE__ dotnet run --disable-build-servers --project $project --framework __FRAMEWORK__ -p:SkipSignAssembly=true -- --filter-method $test --report-xunit-xml --report-xunit-xml-filename result.xml --results-directory /work/results 2>&1 | Tee-Object -FilePath "$work/run.log"
        """);

    private static readonly string HostRunnerBody = Lf("""
        $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payloadB64)) | ConvertFrom-Json
        $work = Join-Path ([IO.Path]::GetTempPath()) ('dx-host-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        $null = New-Item -ItemType Directory -Path $work
        $buildProcess = $null
        $hostProcess = $null
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds([int]$payload.timeoutSeconds)
        try {
            $utf8NoBom = [Text.UTF8Encoding]::new($false)
            $csprojPath = Join-Path $work 'HostSample.csproj'
            [IO.File]::WriteAllText($csprojPath, $payload.csproj, $utf8NoBom)
            [IO.File]::WriteAllText((Join-Path $work 'Program.cs'), $payload.source, $utf8NoBom)
            $buildStartInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
            foreach ($a in @('build', $csprojPath, '-c', 'Release', '--nologo', '-v', 'quiet', '--disable-build-servers')) { $buildStartInfo.ArgumentList.Add($a) }
            $buildStartInfo.WorkingDirectory = $work
            $buildStartInfo.RedirectStandardOutput = $true
            $buildStartInfo.RedirectStandardError = $true
            $buildStartInfo.UseShellExecute = $false
            $buildProcess = [Diagnostics.Process]::new()
            $buildProcess.StartInfo = $buildStartInfo
            if (-not $buildProcess.Start()) { throw 'Could not start host sample build.' }
            $buildStdoutTask = $buildProcess.StandardOutput.ReadToEndAsync()
            $buildStderrTask = $buildProcess.StandardError.ReadToEndAsync()
            $buildRemainingMs = [int][Math]::Ceiling(($deadline - [DateTimeOffset]::UtcNow).TotalMilliseconds)
            if ($buildRemainingMs -le 0 -or -not $buildProcess.WaitForExit($buildRemainingMs)) {
                try { if (-not $buildProcess.HasExited) { $buildProcess.Kill($true) } } catch {}
                $null = $buildProcess.WaitForExit(5000)
                throw "Host sample build timed out after $($payload.timeoutSeconds)s."
            }
            $buildOut = $buildStdoutTask.GetAwaiter().GetResult()
            $buildErr = $buildStderrTask.GetAwaiter().GetResult()
            if ($buildProcess.ExitCode -ne 0) {
                $buildText = ($buildOut + "`n" + $buildErr).Trim()
                throw "Host sample build failed (exit $($buildProcess.ExitCode)): $buildText"
            }
            if ([DateTimeOffset]::UtcNow -ge $deadline) {
                throw "Host sample timed out after $($payload.timeoutSeconds)s before starting host."
            }
            $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $listener.Start()
            $port = $listener.LocalEndpoint.Port
            $listener.Stop()
            $baseUrl = "http://127.0.0.1:$port"
            $startInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
            foreach ($a in @('run','--no-build','-c','Release','--project',$csprojPath)) { $startInfo.ArgumentList.Add($a) }
            $startInfo.Environment['ASPNETCORE_URLS'] = $baseUrl
            $startInfo.Environment['DOTNET_ENVIRONMENT'] = 'Development'
            $startInfo.RedirectStandardOutput = $true
            $startInfo.RedirectStandardError = $true
            $startInfo.UseShellExecute = $false
            $hostProcess = [Diagnostics.Process]::new()
            $hostProcess.StartInfo = $startInfo
            if (-not $hostProcess.Start()) { throw 'Could not start host process.' }
            $stdoutTask = $hostProcess.StandardOutput.ReadToEndAsync()
            $stderrTask = $hostProcess.StandardError.ReadToEndAsync()
            if ($payload.probePath) {
                $probeUrl = $baseUrl + $payload.probePath
                $probed = $false
                $lastError = ''
                $httpClient = [Net.Http.HttpClient]::new()
                $httpClient.Timeout = [TimeSpan]::FromSeconds(3)
                try {
                    while ([DateTimeOffset]::UtcNow -lt $deadline) {
                        if ($hostProcess.HasExited) {
                            $stdOut = $stdoutTask.GetAwaiter().GetResult()
                            $errOut = $stderrTask.GetAwaiter().GetResult()
                            throw "Host exited before probe succeeded (exit $($hostProcess.ExitCode)). $stdOut $errOut"
                        }
                        $probeRemainingMs = [int][Math]::Ceiling(($deadline - [DateTimeOffset]::UtcNow).TotalMilliseconds)
                        if ($probeRemainingMs -le 0) { break }
                        $cts = [Threading.CancellationTokenSource]::new([Math]::Min(3000, $probeRemainingMs))
                        try {
                            $req = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new([string]$payload.probeMethod), $probeUrl)
                            $resp = $httpClient.Send($req, $cts.Token)
                            $statusCode = [int]$resp.StatusCode
                            $body = $resp.Content.ReadAsStringAsync($cts.Token).GetAwaiter().GetResult()
                            if ([int]$payload.expectedStatusCode -gt 0 -and $statusCode -ne [int]$payload.expectedStatusCode) {
                                throw "Expected HTTP $($payload.expectedStatusCode) from $($payload.probePath), got HTTP $statusCode. Body: $body"
                            }
                            if ($payload.expectedBodyContains -and -not $body.Contains([string]$payload.expectedBodyContains, [StringComparison]::Ordinal)) {
                                throw "Expected response body to contain '$($payload.expectedBodyContains)'. Body: $body"
                            }
                            Write-Output "HTTP $statusCode $($payload.probeMethod) $($payload.probePath)"
                            if ($body) { Write-Output $body }
                            $probed = $true
                            break
                        } catch [Net.Http.HttpRequestException] {
                            $lastError = $_.Exception.Message
                            Start-Sleep -Milliseconds 200
                        } catch [Threading.Tasks.TaskCanceledException] {
                            $lastError = $_.Exception.Message
                            Start-Sleep -Milliseconds 200
                        } catch [OperationCanceledException] {
                            $lastError = $_.Exception.Message
                            Start-Sleep -Milliseconds 200
                        } finally {
                            $cts.Dispose()
                        }
                    }
                } finally {
                    $httpClient.Dispose()
                }
                if (-not $probed) { throw "Host probe '$($payload.probeMethod) $($payload.probePath)' timed out after $($payload.timeoutSeconds)s. Last error: $lastError" }
            } else {
                $requiredDelayMs = [Math]::Max([int]$payload.startupDelayMs, 0)
                $delayRemainingMs = [int][Math]::Floor(($deadline - [DateTimeOffset]::UtcNow).TotalMilliseconds)
                $sleepMs = [Math]::Min($requiredDelayMs, [Math]::Max($delayRemainingMs, 0))
                if ($sleepMs -gt 0) { $null = $hostProcess.WaitForExit($sleepMs) }
                # A blocking host that exits at all, even with code 0, did not run for the observation window.
                if ($hostProcess.HasExited) {
                    $stdOut = $stdoutTask.GetAwaiter().GetResult()
                    $errOut = $stderrTask.GetAwaiter().GetResult()
                    throw "Host exited with code $($hostProcess.ExitCode) before the ${requiredDelayMs}ms startup observation ended. $stdOut $errOut"
                }
                if ($delayRemainingMs -lt $requiredDelayMs) {
                    throw "Host startup observation (${requiredDelayMs}ms) timed out after $($payload.timeoutSeconds)s with only $([Math]::Max($delayRemainingMs, 0))ms remaining."
                }
                Write-Output "Host started cleanly and ran for ${requiredDelayMs}ms."
            }
        } finally {
            if ($buildProcess) {
                try {
                    if (-not $buildProcess.HasExited) { $buildProcess.Kill($true) }
                    $null = $buildProcess.WaitForExit(5000)
                } catch {}
                $buildProcess.Dispose()
            }
            if ($hostProcess) {
                try {
                    if (-not $hostProcess.HasExited) { $hostProcess.Kill($true) }
                    $null = $hostProcess.WaitForExit(5000)
                } catch {}
                $hostProcess.Dispose()
            }
            $resolved = [IO.Path]::GetFullPath($work)
            $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('/','\') + [IO.Path]::DirectorySeparatorChar
            if ($resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $resolved)) {
                Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        """);

    private static readonly string HostDockerTemplate = Lf("""
        & {
        #requires -Version 7.0
            $ErrorActionPreference = 'Stop'
            $PSNativeCommandUseErrorActionPreference = $false
            $OutputEncoding = [Text.UTF8Encoding]::new($false)
            [Console]::OutputEncoding = $OutputEncoding
            $null = Get-Command docker -ErrorAction Stop
            docker info *> $null
            if ($LASTEXITCODE -ne 0) { throw 'Docker daemon unavailable.' }
            $runnerB64 = '__RUNNER_B64__'
            $command = '$ErrorActionPreference = "Stop"; $s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd())); $p = Join-Path ([IO.Path]::GetTempPath()) ("dx-host-runner-" + [guid]::NewGuid().ToString("N") + ".ps1"); [IO.File]::WriteAllText($p, $s); try { & pwsh -NoProfile -NonInteractive -File $p; exit $LASTEXITCODE } finally { Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue }'
            $output = (@($runnerB64 | & docker run --rm -i --init --entrypoint pwsh __QUOTED_IMAGE__ -NoProfile -NonInteractive -Command $command) -join [Environment]::NewLine)
            $code = $LASTEXITCODE
            Write-Output $output
            if ($code -ne 0) { throw "Host execution failed in Docker with exit code $code." }
        }

        """);

    // Raw literals keep the checkout's line endings; scripts are always generated with LF.
    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    private static readonly Regex RepositoryPattern = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex CommitPattern = new(@"^[a-fA-F0-9]{40}$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex ProjectPattern = new(@"^[A-Za-z0-9_./-]+\.csproj$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex TestPattern = new(@"^[A-Za-z0-9_.+]+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex FrameworkPattern = new(@"^(?:net\d+\.\d+|net4\d+)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex ImagePattern = new(@"^mcr\.microsoft\.com/dotnet/sdk:[A-Za-z0-9_.-]+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex NetFrameworkPattern = new(@"^net4\d+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex SdkPattern = new(@"^[A-Za-z0-9_.]+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex ProbeMethodPattern = new(@"^(GET|HEAD|POST|PUT|DELETE|OPTIONS|PATCH)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    private static readonly Regex PinPattern = new(@"^[A-Za-z0-9_.-]+@[A-Za-z0-9_.-]+$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    public static RunActionScriptPair ManagedApplicationPair() => RepositoryPair(
        ManagedApplicationRepository, ManagedApplicationCommit, ManagedApplicationProject,
        ManagedApplicationTest, ManagedApplicationFramework, ManagedApplicationImage);

    public static RunActionScriptPair RepositoryPair(string repository, string commit, string project, string test, string framework, string image)
    {
        if (!RepositoryPattern.IsMatch(repository) || !CommitPattern.IsMatch(commit) ||
            !ProjectPattern.IsMatch(project) || project.Split('/').Contains("..") || project.StartsWith('/') ||
            !TestPattern.IsMatch(test) || !FrameworkPattern.IsMatch(framework) || !ImagePattern.IsMatch(image))
        {
            throw new InvalidOperationException("Expected a pinned GitHub repository, relative project, exact xUnit method, TFM and official SDK image.");
        }

        var template = RepositoryTemplate
            .Replace("__COMMIT__", commit, StringComparison.Ordinal)
            .Replace("__REPOSITORY__", repository, StringComparison.Ordinal)
            .Replace("__ARCHIVE__", repository.Split('/')[1], StringComparison.Ordinal)
            .Replace("__PROJECT__", project, StringComparison.Ordinal)
            .Replace("__TEST__", test, StringComparison.Ordinal);
        var native = RepositoryNativeExecute.Replace("__FRAMEWORK__", framework, StringComparison.Ordinal);
        var docker = RepositoryDockerExecute
            .Replace("__FRAMEWORK__", framework, StringComparison.Ordinal)
            .Replace("__IMAGE__", image, StringComparison.Ordinal);
        return new RunActionScriptPair(
            template.Replace("__PREREQUISITE__", "$null = Get-Command dotnet -ErrorAction Stop", StringComparison.Ordinal)
                .Replace("__EXECUTE__", native, StringComparison.Ordinal),
            template.Replace("__PREREQUISITE__", "$null = Get-Command docker -ErrorAction Stop\n    docker info *> $null\n    if ($LASTEXITCODE -ne 0) { throw 'Docker daemon unavailable.' }", StringComparison.Ordinal)
                .Replace("__EXECUTE__", docker, StringComparison.Ordinal));
    }

    public static RunActionScriptPair HostPair(
        string source,
        string framework = "net10.0",
        string sdk = "Microsoft.NET.Sdk.Web",
        IReadOnlyList<string>? dependsOn = null,
        string probePath = "/",
        string probeMethod = "GET",
        int timeoutSeconds = 15,
        int expectedStatusCode = 0,
        string expectedBodyContains = "",
        int startupDelayMs = 1000,
        string image = "codebeltnet/csrun:10")
    {
        if (!FrameworkPattern.IsMatch(framework))
        {
            throw new InvalidOperationException($"Invalid host framework: {framework}");
        }

        if (!SdkPattern.IsMatch(sdk))
        {
            throw new InvalidOperationException($"Invalid host SDK: {sdk}");
        }

        if (!ProbeMethodPattern.IsMatch(probeMethod))
        {
            throw new InvalidOperationException($"Invalid host probeMethod: {probeMethod}");
        }

        if (timeoutSeconds is < 3 or > 300)
        {
            throw new InvalidOperationException("Host timeoutSeconds must be between 3 and 300.");
        }

        var isNetFramework = NetFrameworkPattern.IsMatch(framework);
        var cleanDependsOn = (dependsOn ?? []).Where(pin => !string.IsNullOrWhiteSpace(pin)).ToList();
        foreach (var pin in cleanDependsOn)
        {
            if (!PinPattern.IsMatch(pin))
            {
                throw new InvalidOperationException($"Invalid host dependsOn pin: {pin}");
            }
        }

        var packageLines = cleanDependsOn.Select(pin =>
        {
            var parts = pin.Split('@', 2);
            return $"    <PackageReference Include=\"{parts[0]}\" Version=\"{parts[1]}\" />";
        }).ToList();
        if (isNetFramework && !cleanDependsOn.Any(pin => pin.StartsWith("Microsoft.NETFramework.ReferenceAssemblies@", StringComparison.OrdinalIgnoreCase)))
        {
            packageLines.Add("    <PackageReference Include=\"Microsoft.NETFramework.ReferenceAssemblies\" Version=\"[1.0.3]\" PrivateAssets=\"All\" />");
        }

        var itemGroup = packageLines.Count > 0 ? "\n  <ItemGroup>\n" + string.Join("\n", packageLines) + "\n  </ItemGroup>" : string.Empty;
        var langVersionLine = isNetFramework ? "\n    <LangVersion>latest</LangVersion>" : string.Empty;
        var csproj = $"<Project Sdk=\"{sdk}\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>{framework}</TargetFramework>\n    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>{langVersionLine}\n  </PropertyGroup>{itemGroup}\n</Project>\n";
        var payloadJson = PsJson.Serialize(new JsonObject
        {
            ["csproj"] = csproj,
            ["source"] = source.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\r', '\n') + "\n",
            ["probePath"] = probePath,
            ["probeMethod"] = probeMethod,
            ["timeoutSeconds"] = timeoutSeconds,
            ["expectedStatusCode"] = expectedStatusCode,
            ["expectedBodyContains"] = expectedBodyContains,
            ["startupDelayMs"] = startupDelayMs,
        }).Replace("\r\n", "\n", StringComparison.Ordinal);
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson));
        var runner = HostRunnerBody.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        var native = "& {\n#requires -Version 7.0\n$ErrorActionPreference = 'Stop'\n$PSNativeCommandUseErrorActionPreference = $false\n$OutputEncoding = [Text.UTF8Encoding]::new($false)\n[Console]::OutputEncoding = $OutputEncoding\n$null = Get-Command dotnet -ErrorAction Stop\n$payloadB64 = '"
            + payloadB64 + "'\n" + runner + "\n}\n";
        var runnerB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "$ErrorActionPreference = 'Stop'\n$PSNativeCommandUseErrorActionPreference = $false\n$payloadB64 = '" + payloadB64 + "'\n" + runner + "\n"));
        var quotedImage = "'" + image.Replace("'", "''", StringComparison.Ordinal) + "'";
        var docker = HostDockerTemplate
            .Replace("__RUNNER_B64__", runnerB64, StringComparison.Ordinal)
            .Replace("__QUOTED_IMAGE__", quotedImage, StringComparison.Ordinal);
        return new RunActionScriptPair(native, docker);
    }
}
