using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Verifies the one-shot integration example reference and the blocks <see cref="DocfxRunActionScriptPairs"/>
/// generates: pinned source hash, published parity and PowerShell syntax in-process, and all 28 offline mock
/// scenarios across Native, Docker, and simulated Linux Docker transports in one PowerShell process.
/// </summary>
public sealed partial class OneShotIntegrationExampleTest(ITestOutputHelper output) : Test(output)
{
    private const string ExpectedMaintainedTestHash = "47B0C1FBA94E7B43C8753D0A8242801B328E6B463B6EEDAEB640D4F8A262633E";

    [GeneratedRegex(@"```powershell\r?\n(.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex PowerShellFenceRegex();

    [GeneratedRegex(@"```csharp\r?\n(.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex CSharpFenceRegex();

    [Fact]
    public void PublishedOneShotReference_ShouldMatchPinnedOriginalSourceAndContainTwoPowerShellBlocks()
    {
        var referencePath = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "references", "one-shot-examples.md");
        var document = File.ReadAllText(referencePath);

        var psBlocks = PowerShellFenceRegex().Matches(document);
        Assert.Equal(2, psBlocks.Count);

        var csharpMatch = CSharpFenceRegex().Match(document);
        Assert.True(csharpMatch.Success, "Expected a C# fence in references/one-shot-examples.md.");

        var source = csharpMatch.Groups[1].Value.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        Assert.Equal(ExpectedMaintainedTestHash, hash);
    }

    [Fact]
    public void GeneratedIntegrationExampleBlocks_ShouldMatchPublishedBlocksAndParse()
    {
        var pair = DocfxRunActionScriptPairs.ManagedApplicationPair();
        var document = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "references", "one-shot-examples.md"));
        var blocks = PowerShellFenceRegex().Matches(document);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(pair.Native.ReplaceLineEndings("\n"), blocks[0].Groups[1].Value.ReplaceLineEndings("\n"));
        Assert.Equal(pair.Docker.ReplaceLineEndings("\n"), blocks[1].Groups[1].Value.ReplaceLineEndings("\n"));
        Assert.True(DocfxBuildDocfxImageScript.Parses(pair.Native, out var nativeErrors), nativeErrors);
        Assert.True(DocfxBuildDocfxImageScript.Parses(pair.Docker, out var dockerErrors), dockerErrors);
    }

    [Fact]
    public async Task GeneratedIntegrationExampleBlocks_ShouldPassAllOfflineScenariosAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var pair = DocfxRunActionScriptPairs.ManagedApplicationPair();
        using var dir = new TempDirectory();
        var nativePath = dir.Write("native.ps1", pair.Native).Replace("'", "''", StringComparison.Ordinal);
        var dockerPath = dir.Write("docker.ps1", pair.Docker).Replace("'", "''", StringComparison.Ordinal);

        // Runs the generated blocks against offline function doubles: their runtime behavior is PowerShell's.
        var harness = $$"""
            #requires -Version 7.0
            $ErrorActionPreference = 'Stop'
            $pair = @{ Native = [IO.File]::ReadAllText('{{nativePath}}'); Docker = [IO.File]::ReadAllText('{{dockerPath}}') }
            $checks = 0
            foreach ($transport in @('Native', 'Docker', 'DockerLinux')) {
                $artifact = if ($transport -eq 'Native') { 'Native' } else { 'Docker' }
                $simulateLinux = $transport -eq 'DockerLinux'
                $scenarios = @('pass', 'wrong-test', 'zero', 'skip', 'runner-error', 'missing-report', 'dependency', 'environment')
                if ($artifact -eq 'Docker') { $scenarios += 'daemon' }
                if ($simulateLinux) { $scenarios += @('uid', 'gid') }
                foreach ($scenario in $scenarios) {
                    & {
                        function Invoke-WebRequest { param($Uri, $OutFile) }
                        function Expand-Archive {
                            param($LiteralPath, $DestinationPath)
                            $workspaces.Add((Split-Path $DestinationPath -Parent))
                            $null = New-Item -ItemType Directory -Path "$DestinationPath/xunit-84b13767cb9484f8f3a36a71875662edfdb3e511" -Force
                        }
                        function Get-Command {
                            param($Name, $ErrorAction)
                            if ($scenario -eq 'environment') { throw "Unavailable $Name" }
                        }
                        function Invoke-TestDouble {
                            if ($scenario -eq 'dependency') { $global:LASTEXITCODE = 1; return 'NU1101: dependency unavailable' }
                            $global:LASTEXITCODE = 0
                            if ($scenario -eq 'missing-report') { return }
                            $null = New-Item -ItemType Directory -Path "$work/results" -Force
                            $name = if ($scenario -eq 'wrong-test') { 'Other.Test' } else { $test }
                            $count = if ($scenario -eq 'zero') { '0' } else { '1' }
                            $result = if ($scenario -eq 'skip') { 'Skip' } else { 'Pass' }
                            $errors = if ($scenario -eq 'runner-error') { '1' } else { '0' }
                            $tests = if ($scenario -eq 'zero') { '' } else { "<test name='$name' result='$result'/>" }
                            Set-Content "$work/results/result.xml" "<assemblies><assembly total='$count' passed='$count' errors='$errors'><collection>$tests</collection></assembly></assemblies>"
                            'Offline test double'
                        }
                        function dotnet {
                            if ($transport -ne 'Native') { throw 'Docker block required a host SDK.' }
                            if ('--disable-build-servers' -notin $args) { throw 'Native repository run must enforce --disable-build-servers.' }
                            Invoke-TestDouble
                        }
                        function id {
                            $flag = $args[0]
                            if (-not $simulateLinux) { throw 'Non-Linux block required Unix identity lookup.' }
                            $global:LASTEXITCODE = 0
                            if ($flag -eq '-u') {
                                if ($scenario -eq 'uid') { $global:LASTEXITCODE = 1; return }
                                return '1234'
                            }
                            if ($flag -eq '-g') {
                                if ($scenario -eq 'gid') { $global:LASTEXITCODE = 1; return }
                                return '5678'
                            }
                            throw "Unexpected identity lookup: $flag"
                        }
                        function docker {
                            if ($artifact -ne 'Docker') { throw 'Native block required Docker.' }
                            if ($args[0] -eq 'info') { $global:LASTEXITCODE = if ($scenario -eq 'daemon') { 1 } else { 0 }; return }
                            $dockerRuns.Add(@($args))
                            $imageIndex = [array]::IndexOf($args, 'mcr.microsoft.com/dotnet/sdk:11.0')
                            $options = @($args[0..($imageIndex - 1)])
                            $userIndex = [array]::IndexOf($options, '--user')
                            if ($simulateLinux) {
                                if ($userIndex -lt 0 -or $options[$userIndex + 1] -cne '1234:5678') { throw 'Container must use the host UID:GID on Linux.' }
                            }
                            elseif ($userIndex -ge 0) { throw 'Non-Linux block should keep the Docker Desktop user default.' }
                            foreach ($value in @('HOME=/tmp', 'DOTNET_CLI_HOME=/tmp', 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false')) {
                                $valueIndex = [array]::IndexOf($options, $value)
                                if ($valueIndex -le 0 -or $options[$valueIndex - 1] -cne '--env') { throw "Missing isolated container environment setting: $value" }
                            }
                            if ('--init' -notin $options -or 'MSBUILDDISABLENODEREUSE=1' -notin $options -or '--disable-build-servers' -notin $args) { throw 'A disposable SDK run must reap orphaned processes and avoid persistent build servers.' }
                            Invoke-TestDouble
                        }
                        $failed = $false
                        $warnings = [Collections.Generic.List[string]]::new()
                        $workspaces = [Collections.Generic.List[string]]::new()
                        $dockerRuns = [Collections.Generic.List[object]]::new()
                        function Write-Warning { param($Message) $warnings.Add($Message) }
                        try { & ([scriptblock]::Create($pair.$artifact.Replace('$IsLinux', '$simulateLinux'))) | Out-Null }
                        catch { if ($scenario -eq 'pass') { throw }; $failed = $true }
                        if ($failed -ne ($scenario -ne 'pass')) { throw "$transport/$scenario did not enforce verification." }
                        if ($scenario -in @('uid', 'gid') -and $dockerRuns.Count -ne 0) { throw 'Identity lookup failure started a container.' }
                        foreach ($workspace in $workspaces) {
                            if (Test-Path -LiteralPath $workspace) { throw 'Downloaded workspace leaked.' }
                        }
                        if ($scenario -notin @('environment', 'daemon')) {
                            $warning = @($warnings | Where-Object { "$_" -like '*Diagnostics:*' })
                            if ($scenario -ne 'pass' -and $warning.Count -ne 1) { throw 'Missing failure diagnostics.' }
                            if ($warning.Count) {
                                $diagnostics = ("$($warning[0])" -split 'Diagnostics: ', 2)[1]
                                $workspace = $diagnostics -replace '-diagnostics$', ''
                                if (Test-Path -LiteralPath $workspace) { throw 'Downloaded workspace leaked.' }
                                if ($scenario -eq 'dependency' -and (Get-Content "$diagnostics/run.log" -Raw) -notmatch 'NU1101') { throw 'Dependency diagnostics lost.' }
                                $resolved = [IO.Path]::GetFullPath($diagnostics)
                                $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('/','\') + [IO.Path]::DirectorySeparatorChar
                                if (-not $resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe test cleanup.' }
                                Remove-Item -LiteralPath $resolved -Recurse -Force
                            }
                        }
                    }
                    $checks++
                }
            }
            Write-Output "CHECKS=$checks"
            exit 0
            """;

        var harnessPath = dir.Write("run-one-shot-checks.ps1", harness);
        var result = await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.PwshPath,
            ["-NoProfile", "-NonInteractive", "-File", harnessPath],
            dir.Path,
            ct,
            TimeSpan.FromMinutes(2));

        Assert.True(result.ExitCode == 0, $"Offline integration-example checks failed (exit={result.ExitCode}):{Environment.NewLine}{result.StdOut}{Environment.NewLine}{result.StdErr}");
        Assert.Contains("CHECKS=28", result.StdOut, StringComparison.Ordinal);
    }
}
