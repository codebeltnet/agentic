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
            VerifyUnapprovedSkipMarkers(host, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
