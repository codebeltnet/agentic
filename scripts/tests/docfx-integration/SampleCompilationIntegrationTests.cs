using System.Collections;
using System.IO.Compression;
using System.Text.Json;

internal static class SampleCompilationIntegrationTests
{
    public static void Run(DocfxTestHost host)
    {
        var root = RunActionTarget.NewTempRoot("docfx-sample-integration");
        try
        {
            RunActionTarget.Write(root, ".docfx/docfx.json", """
                {
                  "metadata": [{"src": [{"src": "../", "files": ["src/Demo.csproj"]}], "dest": "api"}],
                  "build": {"content": [{"files": ["*.md"]}], "dest": "_site"}
                }
                """);
            RunActionTarget.Write(root, "AGENTS.md", "<!-- dotnet-docfx-digest:start -->\n<!-- dotnet-docfx-digest:end -->");
            RunActionTarget.Write(root, "src/Demo.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup>
                  <ItemGroup><Compile Remove="Excluded.cs" /></ItemGroup>
                </Project>
                """);
            RunActionTarget.Write(root, "src/Widget.cs", """
                namespace Demo;
                public class Widget {}
                #if NETSTANDARD2_0
                public class Alternate {}
                #endif
                """);
            RunActionTarget.Write(root, "src/Excluded.cs", "public class Excluded {}");
            RunActionTarget.Write(root, ".docfx/guide.md", """
                # Compilation

                ```csharp
                // docfx-context: src/Demo.csproj
                // docfx-source: src/Widget.cs
                public class Widget {}
                ```

                ```csharp
                // docfx-context: src/Demo.csproj
                // docfx-source: src/Widget.cs
                public class Alternate {}
                ```

                ```csharp
                // docfx-context: src/Demo.csproj
                // docfx-source: src/Excluded.cs
                public class Excluded {}
                ```
                """);

            var report = RunValidator(host, root, "--framework", "net10.0");
            host.Equal(1, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(), "only the active, included excerpt compiled");
            var errors = report.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
            host.True(errors.Any(e => e.Contains("excluded by conditional compilation", StringComparison.Ordinal)), "successful MSBuild still rejects an inactive excerpt");
            host.True(errors.Any(e => e.Contains("is not an evaluated Compile item", StringComparison.Ordinal)), "context outside evaluated Compile items is rejected");

            report = RunValidator(host, root, "--framework", "net8.0");
            errors = report.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray();
            host.Equal(1, errors.Count(e => e.Contains("net8.0 is not a declared framework", StringComparison.Ordinal)),
                "multiple bound fences report one evaluation error for the same project");
            host.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(),
                "an undeclared framework supplies no sample evidence");

            RunActionTarget.Write(root, ".docfx/guide.md", """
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
            report = RunValidator(host, root, "--sample-parallelism", "2");
            host.True(report.GetProperty("errors").EnumerateArray().Any(e =>
                e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED" &&
                e.GetProperty("message").GetString()!.Contains("CS0029", StringComparison.Ordinal)),
                "standalone compiler failure preserves the native diagnostic");

            VerifyCompilerEvidenceRequired(host, root);
            VerifyCompilerInputChanged(host, root);
            VerifySharedDependencyFailure(host, root);
            VerifySelfContainedPackageMode(host, root);
            VerifyNativeBuildLog(host, root);
            VerifyLinkedContextRejected(host, root);
            VerifyUnapprovedSkipMarkers(host, root);
            VerifySkipHistory(host, root);
        }
        finally
        {
            var gitObjects = Path.Combine(root, ".git", "objects");
            if (OperatingSystem.IsWindows() && Directory.Exists(gitObjects))
            {
                foreach (var file in Directory.EnumerateFiles(gitObjects, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifySharedDependencyFailure(DocfxTestHost host, string root)
    {
        RunActionTarget.Write(root, "shared-failure/Dependency.csproj", """
            <Project DefaultTargets="Build">
              <Target Name="Build">
                <Error Code="DOCFXDEPENDENCY" Text="The shared dependency failed." />
              </Target>
            </Project>
            """);
        foreach (var name in new[] { "First", "Second" })
        {
            RunActionTarget.Write(root, $"shared-failure/{name}/{name}.csproj", """
                <Project DefaultTargets="Build">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="Input.cs" /></ItemGroup>
                  <Target Name="Restore" />
                  <Target Name="Build">
                    <MSBuild Projects="../Dependency.csproj" Targets="Build" />
                  </Target>
                </Project>
                """);
            RunActionTarget.Write(root, $"shared-failure/{name}/Input.cs", $"public class {name} {{}}");
        }
        RunActionTarget.Write(root, ".docfx/guide.md", """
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
        var report = RunValidator(host, root, "--framework", "net10.0");
        var failures = report.GetProperty("errors").EnumerateArray()
            .Where(e => e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED")
            .Select(e => e.GetProperty("message").GetString()!).ToArray();
        host.Equal(2, failures.Length, "both sample projects have a native failure");
        host.Equal(1, failures.Count(message => message.Contains("DOCFXDEPENDENCY", StringComparison.Ordinal)),
            "the original dependency error belongs to the project that first executed it");
        host.Equal(1, failures.Count(message => message.Contains("Native MSBuild recorded a failed project invocation", StringComparison.Ordinal)),
            "the other project reports its terminal failure when the cached dependency result emits no new diagnostic");
    }

    private static void VerifySelfContainedPackageMode(DocfxTestHost host, string root)
    {
        var page = RunActionTarget.Write(root, "SelfContained.md", """
            ```csharp
            namespace Samples;
            public class Sample {}
            ```
            """);
        var workspace = ScopeTarget.Workspace(host, root, [], [page]);
        var scope = host.New(ScopeTarget.Model(host, "ScopePlan"));
        var options = ProcessUnderTest.ParseOptions(host, "--validate-samples", "--sample-reference-mode", "package", "--quiet", "--json");
        var runner = ProcessUnderTest.CallStatic(host, "ForOptions", options, TimeSpan.FromMinutes(1));
        var report = host.New("Report");
        var validation = host.Assembly.GetType("DocfxSampleValidation") ?? host.Type("DocfxValidator");
        host.InvokeStatic(validation, "ValidateSamples", workspace, options, null, scope, new HashSet<string>(),
            false, 1, null, runner, report);
        host.Equal(1, host.Get<int>(host.GetObj(report, "Summary")!, "SamplesCompiled"),
            "a self-contained sample builds in package mode without project or package references");
    }

    private static void VerifyCompilerInputChanged(DocfxTestHost host, string root)
    {
        RunActionTarget.Write(root, "compiler-inputs/Build.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="ChangeCompilerInputs" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Remove="ExcludedAtBuild.cs" /></ItemGroup>
                <Error Condition="'$(SkipSignAssembly)' != ''" Text="The root signing key must preserve project signing policy." />
              </Target>
            </Project>
            """);
        RunActionTarget.Write(root, "compiler-inputs/Included.cs", "public class Included {}");
        RunActionTarget.Write(root, "compiler-inputs/ExcludedAtBuild.cs", "public class ExcludedAtBuild {}");
        // The root key is a policy marker in this fixture. The sample project itself is unsigned.
        RunActionTarget.Write(root, "Fixture.snk", "fixture key marker");
        RunActionTarget.Write(root, ".docfx/guide.md", """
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
        var report = RunValidator(host, root, "--framework", "net10.0");
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        host.Equal(1, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(),
            $"an included source compiles under the existing signing policy: {string.Join(" | ", errors.Select(e => e.GetRawText()))}");
        host.True(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("No successful native C# compilation of 'compiler-inputs/ExcludedAtBuild.cs'", StringComparison.Ordinal)),
            "evaluated Compile membership cannot substitute for the actual compiler input list");
    }

    private static void VerifySkipHistory(DocfxTestHost host, string root)
    {
        const string marker = "// dotnet-docfx-digest:skip-compile - requires an externally provisioned database schema";
        const string fence = "```csharp\n" + marker + "\nConsole.WriteLine(1);\n```\n";
        RunActionTarget.Write(root, ".docfx/guide.md", "# Skip history\n\n" + fence);
        RunActionTarget.Write(root, ".docfx/skip-compile-allowlist.json", """
            {"entries":[{"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":".docfx/guide.md",
            "symbol":"guide","reason":"requires an externally provisioned database schema","approval":"fixture review","lifetime":"temporary"}]}
            """);

        var git = ProcessUnderTest.Create(host, ["Git"], TimeSpan.FromSeconds(30), quiet: true);
        foreach (var command in new[]
        {
            "init --quiet", "add -- .docfx/guide.md",
            "-c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --quiet -m baseline"
        })
        {
            var result = git.Run("git", command, root, permission: "Git");
            host.Equal(0, result.ExitCode, $"local Git fixture: {command}: {result.StdErr}");
        }

        const string earlierFence = "```csharp\nConsole.WriteLine(0);\n```\n";
        RunActionTarget.Write(root, ".docfx/guide.md", "# Skip history\n\n" + earlierFence + "\n" + fence);
        var moved = RunValidator(host, root);
        var markerReport = moved.GetProperty("skipMarkers").EnumerateArray().Single();
        host.True(markerReport.GetProperty("existedBeforeRun").GetBoolean(), "a moved marker is still found in HEAD");
        host.True(markerReport.GetProperty("approved").GetBoolean(), "the moved marker still has approval");
        host.Equal(1, moved.GetProperty("summary").GetProperty("samplesSkipped").GetInt32(), "the historical approval is used");

        RunActionTarget.Write(root, ".docfx/guide.md", "# Skip history\n\n" + fence.Replace("database schema", "database account"));
        var edited = RunValidator(host, root);
        markerReport = edited.GetProperty("skipMarkers").EnumerateArray().Single();
        host.False(markerReport.GetProperty("existedBeforeRun").GetBoolean(), "changing the reason introduces a marker");
        host.False(markerReport.GetProperty("approved").GetBoolean(), "approval does not transfer to the edited reason");
        host.Equal(0, edited.GetProperty("summary").GetProperty("samplesSkipped").GetInt32(), "the edited waiver does not bypass validation");
    }

    private static void VerifyNativeBuildLog(DocfxTestHost host, string root)
    {
        var project = RunActionTarget.Write(root, "logs/Build.csproj", """
            <Project DefaultTargets="Build">
              <Target Name="Build">
                <Error Code="DOCFXTEST" Text="The build stopped before C# compilation." />
              </Target>
            </Project>
            """);
        var fullLog = Path.Combine(root, "logs", "full.binlog");
        var runner = ProcessUnderTest.Create(host, ["SampleCompile"], TimeSpan.FromSeconds(30), quiet: true);
        var build = runner.Run("dotnet", $"msbuild \"{project}\" -nologo \"-bl:{fullLog};ProjectImports=Embed\"",
            root, permission: "SampleCompile");
        host.True(build.ExitCode != 0, "MSBuild reports the fixture's target failure");
        host.Contains("DOCFXTEST", build.StdOut, "MSBuild executed the fixture target");

        // Read in this long-lived process, then delete at once: any handle the validator kept
        // open would make Windows refuse to remove the logs or their directory.
        var partialLog = VerifyPartialBuildLog(host, project, fullLog);
        foreach (var log in new[] { fullLog, partialLog })
        {
            File.Delete(log);
            host.False(File.Exists(log), $"{Path.GetFileName(log)} is released and deleted while the validator process is alive");
        }
        var logs = Path.GetDirectoryName(fullLog)!;
        Directory.Delete(logs, recursive: true);
        host.False(Directory.Exists(logs), "the build-log directory is deleted while the validator process is alive");
    }

    private static string VerifyPartialBuildLog(DocfxTestHost host, string project, string fullLog)
    {
        (IList Projects, string? Error) Read(string log)
        {
            var args = new object?[] { log, null };
            var validation = host.Assembly.GetType("DocfxSampleValidation") ?? host.Type("DocfxValidator");
            var projects = (IList)host.InvokeStatic(validation, "ReadSampleBuildEvidence", args)!;
            return (projects, (string?)args[1]);
        }

        var full = Read(fullLog);
        host.Equal<string?>(null, full.Error, "a finalized log remains valid evidence for a failed build");
        var projectEvidence = full.Projects.Cast<object>().Single(p => host.Get<string>(p, "Project") == project);
        host.Equal<bool?>(false, host.Get<bool?>(projectEvidence, "Succeeded"), "the native project exit records failure");
        host.True(host.Get<List<string>>(projectEvidence, "Errors").Any(error => error.Contains("DOCFXTEST", StringComparison.Ordinal)),
            "the failed target's native error belongs to its project");

        // Keep the native log header and records, but omit the BuildFinished event and the tail.
        // The end-of-file record closes the stream without asserting that MSBuild completed.
        var dir = Path.GetDirectoryName(host.Assembly.Location)!;
        var logger = System.Reflection.Assembly.LoadFrom(Path.Combine(dir, "StructuredLogger.dll"));
        var binaryLog = logger.GetType("Microsoft.Build.Logging.StructuredLogger.BinaryLog", throwOnError: true)!;
        long finishedOffset;
        using (var stream = File.OpenRead(fullLog))
        {
            var records = (IEnumerable)host.InvokeStatic(binaryLog, "ReadRecords", [typeof(Stream)], [stream])!;
            var finish = records.Cast<object>().Single(r => r.GetType().GetField("Args")?.GetValue(r)?.GetType().Name == "BuildFinishedEventArgs");
            finishedOffset = (long)finish.GetType().GetField("Start")!.GetValue(finish)!;
        }
        var partialLog = Path.Combine(Path.GetDirectoryName(fullLog)!, "partial.binlog");
        using (var input = new GZipStream(File.OpenRead(fullLog), CompressionMode.Decompress))
        using (var output = new GZipStream(File.Create(partialLog), CompressionMode.Compress))
        {
            var data = new byte[checked((int)finishedOffset)];
            input.ReadExactly(data);
            output.Write(data);
            output.WriteByte(0); // MSBuild EndOfFile record.
        }
        var partial = Read(partialLog);
        host.Contains("The native build log was not finalized", partial.Error!, "a readable partial log cannot validate a sample");
        host.True(partial.Projects.Cast<object>().Any(p => host.Get<string>(p, "Project") == project),
            "partial evidence retains project events before the missing build completion");
        return partialLog;
    }

    private static void VerifyLinkedContextRejected(DocfxTestHost host, string root)
    {
        var target = RunActionTarget.Write(root, "uncompiled/LinkedTarget.cs", "public class LinkedTarget {}");
        var link = Path.Combine(root, ".docfx", "Linked.cs");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        {
            Console.WriteLine("Linked context integration requires Windows symbolic link privileges. Linux runs this case.");
            return;
        }

        RunActionTarget.Write(root, ".docfx/guide.md", """
            # Linked source

            ```csharp
            // docfx-context: uncompiled/DocsOnly.csproj
            // docfx-source: .docfx/Linked.cs
            public class LinkedTarget {}
            ```
            """);
        var report = RunValidator(host, root);
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        host.True(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Linked context paths are unsupported", StringComparison.Ordinal)),
            "a file symlink is rejected even when its target and excerpt are inside the repository");
        host.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(),
            "a linked context supplies no compilation evidence");
    }

    private static void VerifyUnapprovedSkipMarkers(DocfxTestHost host, string root)
    {
        RunActionTarget.Write(root, ".docfx/guide.md", """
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
        var report = RunValidator(host, root);
        var errors = report.GetProperty("errors").EnumerateArray()
            .Select(error => error.GetProperty("code").GetString()).ToArray();
        foreach (var code in new[] { "SAMPLE_SKIP_REASON_MISSING", "SAMPLE_SKIP_REASON_INSUFFICIENT", "SAMPLE_SKIP_NOT_ALLOWLISTED" })
        {
            host.Equal(1, errors.Count(error => error == code), $"the waiver is rejected with {code}");
        }

        host.Equal(3, errors.Count(error => error == "SAMPLE_STRUCTURE_INVALID"),
            "each unapproved waiver still requires valid sample structure");
        var summary = report.GetProperty("summary");
        host.Equal(3, summary.GetProperty("newlyIntroducedSkipMarkers").GetInt32(), "no marker existed before the run");
        host.Equal(0, summary.GetProperty("samplesSkipped").GetInt32(), "unapproved waivers never bypass validation");
    }

    private static void VerifyCompilerEvidenceRequired(DocfxTestHost host, string root)
    {
        RunActionTarget.Write(root, "uncompiled/DocsOnly.csproj", """
            <Project>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
              <Target Name="Restore" />
              <Target Name="Build" />
            </Project>
            """);
        RunActionTarget.Write(root, "uncompiled/Uncompiled.cs", "public class Uncompiled {}");
        RunActionTarget.Write(root, ".docfx/guide.md", """
            # Compiler evidence

            ```csharp
            // docfx-context: uncompiled/DocsOnly.csproj
            // docfx-source: uncompiled/Uncompiled.cs
            public class Uncompiled {}
            ```
            """);
        var report = RunValidator(host, root, "--framework", "net10.0");
        var errors = report.GetProperty("errors").EnumerateArray().ToArray();
        host.True(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("No successful native C# compilation", StringComparison.Ordinal)),
            "a Compile item in a project with an empty Build target remains unverified");
        host.False(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_COMPILE_FAILED"),
            "missing compiler evidence does not fabricate a project-specific compiler failure");
        host.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(),
            "an empty Build target validates no samples");

        RunActionTarget.Write(root, "uncompiled/Directory.Build.props", """
            <Project>
              <Import Project="Missing.props" />
            </Project>
            """);
        RunActionTarget.Write(root, "uncompiled/DocsOnly.csproj", """
            <Project>
              <Import Project="Directory.Build.props" />
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
            </Project>
            """);
        report = RunValidator(host, root, "--framework", "net10.0");
        errors = report.GetProperty("errors").EnumerateArray().ToArray();
        host.True(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Cannot establish evaluated Compile membership", StringComparison.Ordinal) &&
            e.GetProperty("message").GetString()!.Contains("MSB4019", StringComparison.Ordinal)),
            "a real SDK evaluation failure retains its native diagnostic");
        host.Equal(0, report.GetProperty("summary").GetProperty("samplesCompiled").GetInt32(),
            "an evaluation failure cannot validate a context");

        RunActionTarget.Write(root, "uncompiled/DocsOnly.csproj", """
            <Project>
              <Import Project="Missing.props" Condition="'$(TargetFramework)' == 'net10.0'" />
              <PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><Compile Include="Uncompiled.cs" /></ItemGroup>
            </Project>
            """);
        report = RunValidator(host, root, "--framework", "net10.0");
        errors = report.GetProperty("errors").EnumerateArray().ToArray();
        host.True(errors.Any(e => e.GetProperty("code").GetString() == "SAMPLE_CONTEXT_INVALID" &&
            e.GetProperty("message").GetString()!.Contains("Cannot establish evaluated Compile membership", StringComparison.Ordinal) &&
            e.GetProperty("message").GetString()!.Contains("MSB4019", StringComparison.Ordinal)),
            "an import that fails only in the inner framework build retains the native diagnostic");
    }

    private static JsonElement RunValidator(DocfxTestHost host, string root, params string[] options)
    {
        var stdout = Console.Out;
        using var buffer = new StringWriter();
        try
        {
            Console.SetOut(buffer);
            host.InvokeStatic(host.Type("DocfxValidator"), "Run",
                (object)new[] { "--repo-root", root, "--json", "--quiet", "--validate-samples" }.Concat(options).ToArray());
            using var document = JsonDocument.Parse(buffer.ToString());
            return document.RootElement.Clone();
        }
        finally
        {
            Console.SetOut(stdout);
        }
    }
}
