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
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
