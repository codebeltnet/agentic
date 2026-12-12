using System.IO.Compression;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging.StructuredLogger;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Sample-compilation integration tests that do not capture <see cref="Console.Out"/>:
/// self-contained package-mode compilation and native MSBuild binary log evidence/handle release.
/// </summary>
public sealed class SampleBuildEvidenceIntegrationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public void ValidateSamples_ShouldCompileSelfContainedSampleInPackageMode()
    {
        var page = _temp.Write("SelfContained.md", """
            ```csharp
            namespace Samples;
            public class Sample {}
            ```
            """);
        var workspace = DocfxModels.Workspace(_temp.Path, projects: [], markdownFiles: [page]);
        Assert.True(DocfxCliOptions.TryParse(["--validate-samples", "--sample-reference-mode", "package", "--quiet", "--json"], out var options, out var error, out _), error);
        var runner = DocfxProcessRunner.ForOptions(options, TimeSpan.FromMinutes(1));
        var report = new Report();

        DocfxSampleValidation.ValidateSamples(workspace, options, changedFiles: null, new ScopePlan(), new HashSet<string>(),
            hasStrongNameKey: false, defaultParallelism: 1, consumerApiSession: null!, runner, report);

        Assert.Equal(1, report.Summary.SamplesCompiled);
    }

    [Fact]
    public void ReadSampleBuildEvidence_ShouldReleaseHandlesAndRejectUnfinalizedBinlog()
    {
        var project = _temp.Write("logs/Build.csproj", """
            <Project DefaultTargets="Build">
              <Target Name="Build">
                <Error Code="DOCFXTEST" Text="The build stopped before C# compilation." />
              </Target>
            </Project>
            """);
        var fullLog = _temp.Combine("logs", "full.binlog");
        var runner = new DocfxProcessRunner([ProcessPermission.SampleCompile], TimeSpan.FromSeconds(30), quietProgress: true);
        var build = runner.Run("dotnet", $"msbuild \"{project}\" -nologo \"-bl:{fullLog};ProjectImports=Embed\"",
            _temp.Path, permission: ProcessPermission.SampleCompile, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(0, build.ExitCode);
        Assert.Contains("DOCFXTEST", build.StdOut, StringComparison.Ordinal);

        var fullProjects = DocfxSampleValidation.ReadSampleBuildEvidence(fullLog, out var fullError);
        Assert.Null(fullError);
        var projectEvidence = Assert.Single(fullProjects, p => p.Project == project);
        Assert.Equal(false, projectEvidence.Succeeded);
        Assert.Contains(projectEvidence.Errors, error => error.Contains("DOCFXTEST", StringComparison.Ordinal));

        long finishedOffset;
        using (var stream = File.OpenRead(fullLog))
        {
            var finish = BinaryLog.ReadRecords(stream).Single(r => r.Args is BuildFinishedEventArgs);
            finishedOffset = finish.Start;
        }

        var partialLog = _temp.Combine("logs", "partial.binlog");
        using (var input = new GZipStream(File.OpenRead(fullLog), CompressionMode.Decompress))
        using (var outputStream = new GZipStream(File.Create(partialLog), CompressionMode.Compress))
        {
            var data = new byte[checked((int)finishedOffset)];
            input.ReadExactly(data);
            outputStream.Write(data);
            outputStream.WriteByte(0); // MSBuild EndOfFile record.
        }

        var partialProjects = DocfxSampleValidation.ReadSampleBuildEvidence(partialLog, out var partialError);
        Assert.Contains("The native build log was not finalized", partialError!, StringComparison.Ordinal);
        Assert.Contains(partialProjects, p => p.Project == project);

        // Verify the validator closed all handles so Windows allows immediate deletion.
        foreach (var log in new[] { fullLog, partialLog })
        {
            File.Delete(log);
            Assert.False(File.Exists(log));
        }

        var logsDir = Path.GetDirectoryName(fullLog)!;
        Directory.Delete(logsDir, recursive: true);
        Assert.False(Directory.Exists(logsDir));
    }
}

/// <summary>
/// Real-SDK sample compilation integration tests through <see cref="DocfxValidator.Run"/>.
/// Runs in <see cref="ConsoleCollection"/> because the validator emits JSON to <see cref="Console.Out"/>.
/// </summary>
public sealed class SampleCompilationIntegrationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    private string CreateBaseRepo(string name)
    {
        var repo = _temp.Combine(name);
        _temp.Write($"{name}/.docfx/docfx.json", """
            {
              "metadata": [{"src": [{"src": "../", "files": ["src/Demo.csproj"]}], "dest": "api"}],
              "build": {"content": [{"files": ["*.md"]}], "dest": "_site"}
            }
            """);
        _temp.Write($"{name}/AGENTS.md", "<!-- dotnet-docfx-digest:start -->\n<!-- dotnet-docfx-digest:end -->");
        _temp.Write($"{name}/src/Demo.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><Compile Remove="Excluded.cs" /></ItemGroup>
            </Project>
            """);
        _temp.Write($"{name}/src/Widget.cs", """
            namespace Demo;
            public class Widget
            {
                public int Value() => 42;
                public int Other() => 0;
            }
            """);
        _temp.Write($"{name}/src/Alternate.cs", """
            #if NETSTANDARD2_0
            public class Alternate {}
            #endif
            """);
        _temp.Write($"{name}/src/Excluded.cs", "public class Excluded {}");
        return repo;
    }

    private static JsonElement RunValidator(string repo, params string[] options)
    {
        var outputText = ConsoleCapture.Run(() =>
            DocfxValidator.Run(["--repo-root", repo, "--json", "--quiet", "--validate-samples", .. options]));
        using var document = JsonDocument.Parse(outputText);
        return document.RootElement.Clone();
    }

    [Fact]
    public void ValidateSamples_ShouldEnforceActiveCompileItemsAndDeclaredFrameworks()
    {
        var repo = CreateBaseRepo("context");
        _temp.Write("context/.docfx/guide.md", """
            # Compilation

            ```csharp
            // docfx-context: src/Demo.csproj
            // docfx-source: src/Widget.cs
            namespace Demo;
            public class Widget
            {
                public int Value() => 42;
            }
            ```

            ```csharp
            // docfx-context: src/Demo.csproj
            // docfx-source: src/Alternate.cs
            public class Alternate {}
            ```

            ```csharp
            // docfx-context: src/Demo.csproj
            // docfx-source: src/Excluded.cs
            public class Excluded {}
            ```
            """);

        var report = RunValidator(repo, "--framework", "net10.0");
        Assert.Equal(1, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());
        var errors = report.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
        Assert.Contains(errors, e => e.Contains("excluded by conditional compilation", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("is not an evaluated Compile item", StringComparison.Ordinal));

        report = RunValidator(repo, "--framework", "net8.0");
        errors = report.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
        Assert.Equal(1, errors.Count(e => e.Contains("net8.0 is not a declared framework", StringComparison.Ordinal)));
        Assert.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());
    }

    [Fact]
    public void ValidateSamples_ShouldPreserveNativeDiagnosticForBrokenStandaloneSample()
    {
        var repo = CreateBaseRepo("standalone");
        _temp.Write("standalone/.docfx/guide.md", """
            # Standalone samples

            ```csharp
            using Demo;
            namespace Samples;
            public class Valid { public Widget Create() => new(); }
            ```

            ```csharp
            namespace Samples;
            public class Invalid { public int Value => "wrong"; }
            ```
            """);

        var report = RunValidator(repo, "--sample-parallelism", "2");

        Assert.Contains(report.GetProperty("errors").EnumerateArray(), e =>
            e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED" &&
            e.GetProperty("message").GetString()!.Contains("CS0029", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateSamples_ShouldRequireRealCompilerEvidenceAndPreserveEvaluationErrors()
    {
        var repo = CreateBaseRepo("evidence");
        _temp.Write("evidence/uncompiled/DocsOnly.csproj", """
            <Project>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
              <Target Name="Restore" />
              <Target Name="Build" />
            </Project>
            """);
        _temp.Write("evidence/uncompiled/Uncompiled.cs", "public class Uncompiled {}");
        _temp.Write("evidence/.docfx/guide.md", """
            # Compiler evidence

            ```csharp
            // docfx-context: uncompiled/DocsOnly.csproj
            // docfx-source: uncompiled/Uncompiled.cs
            public class Uncompiled {}
            ```
            """);

        var report = RunValidator(repo, "--framework", "net10.0");
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Contains(errors, e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("No successful native C# compilation", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED");
        Assert.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());

        _temp.Write("evidence/uncompiled/Directory.Build.props", """
            <Project>
              <Import Project="Missing.props" />
            </Project>
            """);
        _temp.Write("evidence/uncompiled/DocsOnly.csproj", """
            <Project>
              <Import Project="Directory.Build.props" />
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
            </Project>
            """);
        report = RunValidator(repo, "--framework", "net10.0");
        errors = report.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Contains(errors, e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Cannot establish evaluated Compile membership", StringComparison.Ordinal) &&
            e.GetProperty("message").GetString()!.Contains("MSB4019", StringComparison.Ordinal));
        Assert.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());

        _temp.Write("evidence/uncompiled/DocsOnly.csproj", """
            <Project>
              <Import Project="Missing.props" Condition="'$(TargetFramework)' == 'net10.0'" />
              <PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
            </Project>
            """);
        report = RunValidator(repo, "--framework", "net10.0");
        errors = report.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Contains(errors, e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Cannot establish evaluated Compile membership", StringComparison.Ordinal) &&
            e.GetProperty("message").GetString()!.Contains("MSB4019", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateSamples_ShouldDetectCompilerInputsRemovedBeforeCoreCompile()
    {
        var repo = CreateBaseRepo("inputs");
        _temp.Write("inputs/compiler-inputs/Build.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="ChangeCompilerInputs" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Remove="ExcludedAtBuild.cs" /></ItemGroup>
                <Error Condition="'$(SkipSignAssembly)' != ''" Text="The root signing key must preserve project signing policy." />
              </Target>
            </Project>
            """);
        _temp.Write("inputs/compiler-inputs/Included.cs", "public class Included {}");
        _temp.Write("inputs/compiler-inputs/ExcludedAtBuild.cs", "public class ExcludedAtBuild {}");
        _temp.Write("inputs/Fixture.snk", "fixture key marker");
        _temp.Write("inputs/.docfx/guide.md", """
            # Compiler inputs

            ```csharp
            // docfx-context: compiler-inputs/Build.csproj
            // docfx-source: compiler-inputs/Included.cs
            public class Included {}
            ```

            ```csharp
            // docfx-context: compiler-inputs/Build.csproj
            // docfx-source: compiler-inputs/ExcludedAtBuild.cs
            public class ExcludedAtBuild {}
            ```
            """);

        var report = RunValidator(repo, "--framework", "net10.0");
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Equal(1, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());
        Assert.Contains(errors, e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("No successful native C# compilation of 'compiler-inputs/ExcludedAtBuild.cs'", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateSamples_ShouldAttributeSharedDependencyFailureToBothProjects()
    {
        var repo = CreateBaseRepo("shared");
        _temp.Write("shared/shared-failure/Dependency.csproj", """
            <Project DefaultTargets="Build">
              <Target Name="Build">
                <Error Code="DOCFXDEPENDENCY" Text="The shared dependency failed." />
              </Target>
            </Project>
            """);
        foreach (var name in new[] { "First", "Second" })
        {
            _temp.Write($"shared/shared-failure/{name}/{name}.csproj", """
                <Project DefaultTargets="Build">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="Input.cs" /></ItemGroup>
                  <Target Name="Restore" />
                  <Target Name="Build">
                    <MSBuild Projects="../Dependency.csproj" Targets="Build" />
                  </Target>
                </Project>
                """);
            _temp.Write($"shared/shared-failure/{name}/Input.cs", $"public class {name} {{}}");
        }

        _temp.Write("shared/.docfx/guide.md", """
            # Shared dependency

            ```csharp
            // docfx-context: shared-failure/First/First.csproj
            // docfx-source: shared-failure/First/Input.cs
            public class First {}
            ```

            ```csharp
            // docfx-context: shared-failure/Second/Second.csproj
            // docfx-source: shared-failure/Second/Input.cs
            public class Second {}
            ```
            """);

        var report = RunValidator(repo, "--framework", "net10.0");
        var failures = report.GetProperty("errors").EnumerateArray()
            .Where(e => e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED")
            .Select(e => e.GetProperty("message").GetString()!).ToArray();

        Assert.Equal(2, failures.Length);
        Assert.Equal(1, failures.Count(message => message.Contains("DOCFXDEPENDENCY", StringComparison.Ordinal)));
        Assert.Equal(1, failures.Count(message => message.Contains("Native MSBuild recorded a failed project invocation", StringComparison.Ordinal)));
    }

    [Fact]
    public void ValidateSamples_ShouldRejectLinkedContextPaths()
    {
        var repo = CreateBaseRepo("symlink");
        _temp.Write("symlink/uncompiled/DocsOnly.csproj", """
            <Project>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="LinkedTarget.cs" /></ItemGroup>
              <Target Name="Restore" />
              <Target Name="Build" />
            </Project>
            """);
        var target = _temp.Write("symlink/uncompiled/LinkedTarget.cs", "public class LinkedTarget {}");
        var link = Path.Combine(repo, ".docfx", "Linked.cs");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        {
            TestOutput.WriteLine("Linked context integration requires Windows symbolic link privileges. Linux runs this case.");
            return;
        }

        _temp.Write("symlink/.docfx/guide.md", """
            # Linked source

            ```csharp
            // docfx-context: uncompiled/DocsOnly.csproj
            // docfx-source: .docfx/Linked.cs
            public class LinkedTarget {}
            ```
            """);

        var report = RunValidator(repo);
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Contains(errors, e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Linked context paths are unsupported", StringComparison.Ordinal));
        Assert.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32());
    }

    [Fact]
    public void ValidateSamples_ShouldRejectUnapprovedSkipMarkers()
    {
        var repo = CreateBaseRepo("skip-unapproved");
        _temp.Write("skip-unapproved/.docfx/guide.md", """
            # Invalid sample waivers

            ```csharp
            // dotnet-docfx-digest:skip-compile
            Console.WriteLine(1);
            ```

            ```csharp
            // dotnet-docfx-digest:skip-compile - requires a NuGet package
            Console.WriteLine(2);
            ```

            ```csharp
            // dotnet-docfx-digest:skip-compile - requires an externally provisioned database schema
            Console.WriteLine(3);
            ```
            """);

        var report = RunValidator(repo);
        var errors = report.GetProperty("errors").EnumerateArray()
            .Select(error => error.GetProperty("code").GetString()).ToArray();
        foreach (var code in new[] { "SAMPLE_SKIP_REASON_MISSING", "SAMPLE_SKIP_REASON_INSUFFICIENT", "SAMPLE_SKIP_NOT_ALLOWLISTED" })
        {
            Assert.Equal(1, errors.Count(error => error == code));
        }

        Assert.Equal(3, errors.Count(error => error == "SAMPLE_STRUCTURE_INVALID"));
        var summary = report.GetProperty("summary");
        Assert.Equal(3, summary.GetProperty("newlyIntroducedSkipMarkers").GetInt32());
        Assert.Equal(0, summary.GetProperty("samplesSkipped").GetInt32());
    }

    [Fact]
    public void ValidateSamples_ShouldTrackSkipMarkerHistoryAcrossMovesAndReasonEdits()
    {
        var repo = CreateBaseRepo("skip-history");
        const string marker = "// dotnet-docfx-digest:skip-compile - requires an externally provisioned database schema";
        const string fence = "```csharp\n" + marker + "\nConsole.WriteLine(1);\n```\n";
        _temp.Write("skip-history/.docfx/guide.md", "# Skip history\n\n" + fence);
        _temp.Write("skip-history/.docfx/skip-compile-allowlist.json", """
            {"entries":[{"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":".docfx/guide.md",
            "symbol":"guide","reason":"requires an externally provisioned database schema","approval":"fixture review","lifetime":"temporary"}]}
            """);

        var git = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(30), quietProgress: true);
        foreach (var command in new[]
                 {
                     "init --quiet",
                     "add -- .docfx/guide.md",
                     "-c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --quiet -m baseline"
                 })
        {
            var result = git.Run("git", command, repo, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.ExitCode == 0, $"local Git fixture: {command}: {result.StdErr}");
        }

        const string earlierFence = "```csharp\nConsole.WriteLine(0);\n```\n";
        _temp.Write("skip-history/.docfx/guide.md", "# Skip history\n\n" + earlierFence + "\n" + fence);
        var moved = RunValidator(repo);
        var markerReport = Assert.Single(moved.GetProperty("skipMarkers").EnumerateArray());
        Assert.True(markerReport.GetProperty("existedBeforeRun").GetBoolean());
        Assert.True(markerReport.GetProperty("approved").GetBoolean());
        Assert.Equal(1, moved.GetProperty("summary").GetProperty("samplesSkipped").GetInt32());

        _temp.Write("skip-history/.docfx/guide.md", "# Skip history\n\n" + fence.Replace("database schema", "database account", StringComparison.Ordinal));
        var edited = RunValidator(repo);
        markerReport = Assert.Single(edited.GetProperty("skipMarkers").EnumerateArray());
        Assert.False(markerReport.GetProperty("existedBeforeRun").GetBoolean());
        Assert.False(markerReport.GetProperty("approved").GetBoolean());
        Assert.Equal(0, edited.GetProperty("summary").GetProperty("samplesSkipped").GetInt32());
    }
}
