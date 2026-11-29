using System.Collections;
using System.Reflection;

internal static class BehavioralInventoryTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxValidator");
        var wsType = h.NestedType("DocfxValidator", "ValidationWorkspace");
        var projectInfoType = ConsumerApiTestTarget.ProjectInfoType(h);
        var packetType = h.NestedType("DocfxValidator", "ProjectPacket");
        var gitStateType = h.NestedType("DocfxValidator", "GitState");
        var scopePlanType = h.NestedType("DocfxValidator", "ScopePlan");
        var apiModelType = h.Type("ApiModel");
        var nsInfoType = h.Type("NamespaceInfo");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var sectionType = h.Type("OverwriteSection");
        var skipEntryType = h.NestedType("DocfxValidator", "ApprovedSkipEntry");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-beh-inv-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var docfxWs = Path.Combine(tempDir, ".docfx");
            var typesDir = Path.Combine(docfxWs, "api", "types");
            var nsDir = Path.Combine(docfxWs, "api", "namespaces");
            var srcA = Path.Combine(tempDir, "src", "Demo.Core");
            var srcB = Path.Combine(tempDir, "src", "Demo.Dep");
            var srcBad = Path.Combine(tempDir, "src", "Demo.Bad");
            var srcApp = Path.Combine(tempDir, "app", "Demo.App");
            Directory.CreateDirectory(typesDir);
            Directory.CreateDirectory(nsDir);
            Directory.CreateDirectory(srcA);
            Directory.CreateDirectory(srcB);
            Directory.CreateDirectory(srcBad);
            Directory.CreateDirectory(srcApp);

            File.WriteAllText(Path.Combine(tempDir, "Directory.Packages.props"), "<Project />");

            var projAPath = Path.Combine(srcA, "Demo.Core.csproj");
            var projBPath = Path.Combine(srcB, "Demo.Dep.csproj");
            var projBadPath = Path.Combine(srcBad, "Demo.Bad.csproj");
            var projMissingPath = Path.Combine(tempDir, "src", "Missing", "Missing.csproj");
            var projAppPath = Path.Combine(srcApp, "Demo.App.csproj");

            // Project A <-> Project B cycle + duplicate ref + blank Include ref
            File.WriteAllText(projAPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                    <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                    <ProjectReference Include="   " />
                    <ProjectReference />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(projBPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(projBadPath, "<Project><Broken");
            File.WriteAllText(projAppPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

            File.WriteAllText(Path.Combine(srcA, "TokenReader.cs"), """
                namespace Demo.Core;

                public sealed class TokenReader
                {
                    public TokenReader(string input) => Input = input;
                    public string Input { get; }
                }

                public static class TokenReaderExtensions
                {
                    public static TokenReader CreateReader(this string input) => new TokenReader(input);
                }
                """);
            File.WriteAllText(Path.Combine(srcA, "PlainModel.cs"), """
                namespace Demo.Core;

                public sealed class PlainModel
                {
                    public string Name { get; set; } = string.Empty;
                }
                """);
            File.WriteAllText(Path.Combine(srcB, "Helper.cs"), "namespace Demo.Dep; public static class Helper {}");
            var appProgPath = Path.Combine(srcApp, "Program.cs");
            File.WriteAllText(appProgPath, "using System;\nConsole.WriteLine(\"bound\");\n");

            // Markdown files covering:
            // - Type with 2 fences (matched by exampleId + unmatched ordinal 2)
            // - Type matched by uid|sourceSha256
            // - Type matched by sole uid (ordinal 1)
            // - Context-bound example
            // - Standalone Main + top-level + Fact + Theory + syntax error + library snippet
            // - Namespace page (uid == ns)
            // - No-fence page (skipped)
            // - Frontmatter-less page (owner.Uid == null)
            var mdReader = Path.Combine(typesDir, "Demo.Core.TokenReader.md");
            File.WriteAllText(mdReader, """
                ---
                uid: Demo.Core.TokenReader
                example: *content
                ---
                Demonstrates reading tokens.

                ```csharp
                using System;
                using Demo.Core;
                var reader = "abc".CreateReader();
                Console.WriteLine(reader.Input);
                ```

                Second snippet:

                ```csharp
                public static class Runner { public static void Main() => System.Console.WriteLine("main"); }
                ```
                """);

            var mdHashMatch = Path.Combine(typesDir, "Demo.Core.PlainModel.md");
            var hashSnippet = "var model = new PlainModel();\nSystem.Console.WriteLine(model.Name);";
            var hashSnippetSha = (string)h.InvokeStatic(h.Type("DocfxBehavioralEvidence"), "ComputeSha256Hex", hashSnippet)!;
            File.WriteAllText(mdHashMatch, $"""
                ---
                uid: Demo.Core.PlainModel
                example: *content
                ---
                Plain model usage.

                ```csharp
                {hashSnippet}
                ```
                """);

            var mdSole = Path.Combine(typesDir, "Demo.Core.SoleType.md");
            File.WriteAllText(mdSole, """
                ---
                uid: Demo.Core.SoleType
                example: *content
                ---
                Sole UID settings match and Fact test.

                ```csharp
                using Xunit;
                public class SoleTests { [Fact] public void Works() {} }
                ```
                """);

            var mdBound = Path.Combine(typesDir, "Demo.Core.BoundType.md");
            File.WriteAllText(mdBound, """
                ---
                uid: Demo.Core.BoundType
                example: *content
                ---
                Maintained source binding.

                ```csharp
                // docfx-context: app/Demo.App/Demo.App.csproj
                // docfx-source: app/Demo.App/Program.cs
                using System;
                Console.WriteLine("bound");
                ```
                """);

            var mdSyntax = Path.Combine(typesDir, "Demo.Bad.BrokenType.md");
            File.WriteAllText(mdSyntax, """
                ---
                uid: Demo.Bad.BrokenType
                example: *content
                ---
                Syntax error and library snippet.

                ```csharp
                class Broken { void M(
                ```

                ```csharp
                public class LibOnly { public int Value => 1; }
                ```
                """);

            var mdNs = Path.Combine(nsDir, "Demo.Core.md");
            File.WriteAllText(mdNs, """
                ---
                uid: Demo.Core
                summary: *content
                ---
                Namespace overview with code.

                ```csharp
                using Xunit;
                public class NsTests { [TheoryAttribute] public void T() {} }
                ```
                """);

            var mdNoFence = Path.Combine(typesDir, "Demo.Empty.md");
            File.WriteAllText(mdNoFence, "---\nuid: Demo.Empty\n---\nNo fences here.\n");

            var mdNoUid = Path.Combine(typesDir, "Unowned.md");
            File.WriteAllText(mdNoUid, "Just a standalone fence without frontmatter.\n\n```csharp\nSystem.Console.WriteLine(42);\n```\n");

            var mdMultiSection = Path.Combine(typesDir, "Demo.Core.Multi.md");
            File.WriteAllText(mdMultiSection, """
                Preamble snippet before first overwrite section:

                ```csharp
                System.Console.WriteLine("Pre");
                ```

                ---
                uid: Demo.Core.MultiA
                example: *content
                ---
                First section.

                ```csharp
                System.Console.WriteLine("A");
                ```

                ---
                uid: Demo.Core.MultiB
                example: *content
                ---
                Second section.

                ```csharp
                System.Console.WriteLine("B");
                ```
                """);

            // Settings & manifest JSON
            var settingsPath = Path.Combine(docfxWs, "run-actions.settings.json");
            var manifestPath = Path.Combine(docfxWs, "run-actions.manifest.json");
            File.WriteAllText(settingsPath, $$"""
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "console", "framework": "net10.0" } },
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "test" } },
                { "exampleId": " ", "uid": "Demo.Core.PlainModel", "sourceSha256": "{{hashSnippetSha}}", "repository": "acme/demo" },
                { "uid": "Demo.Core.PlainModel", "sourceSha256": "OTHER", "repository": "acme/other" },
                { "uid": "Demo.Core.SoleType", "manifest": { "mode": "test" } },
                { "uid": " " }
              ]
            }
            """);
            File.WriteAllText(manifestPath, """
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "strategy": "standalone", "transports": ["native", "docker"] },
                { "exampleId": "  ", "strategy": "host" }
              ]
            }
            """);

            object MakeProjectInfo(string path, string asm, bool isTest = false, string? pkg = null) =>
                h.New(projectInfoType, path, asm, new List<string> { "net10.0" }, isTest, pkg ?? asm);

            var pCore = MakeProjectInfo(projAPath, "Demo.Core");
            var pDep = MakeProjectInfo(projBPath, "Demo.Dep");
            var pBad = MakeProjectInfo(projBadPath, "Demo.Bad");
            var pMissing = MakeProjectInfo(projMissingPath, "Missing");
            var allProjects = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
            allProjects.Add(pCore);
            allProjects.Add(pDep);
            allProjects.Add(pBad);
            allProjects.Add(pMissing);

            var libProjects = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
            libProjects.Add(pCore);
            libProjects.Add(pDep);
            libProjects.Add(pBad);
            libProjects.Add(pMissing);

            object MakeWs(List<string> mdFiles)
            {
                var ws = Activator.CreateInstance(wsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
                h.Set(ws, "RepoRoot", tempDir);
                h.Set(ws, "DocfxPath", Path.Combine(docfxWs, "docfx.json"));
                h.Set(ws, "DocfxWorkspace", docfxWs);
                h.Set(ws, "Projects", allProjects);
                h.Set(ws, "LibraryProjects", libProjects);
                h.Set(ws, "MarkdownFiles", mdFiles);
                h.Set(ws, "MarkdownTextByPath", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                h.Set(ws, "OverwriteSections", Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!);
                h.Set(ws, "SkipAllowlistEntries", Activator.CreateInstance(typeof(List<>).MakeGenericType(skipEntryType))!);

                var nsMap = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
                var coreList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
                coreList.Add(pCore);
                nsMap["Demo.Core"] = coreList;
                nsMap["Demo"] = coreList;
                var badList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
                badList.Add(pBad);
                badList.Add(pMissing);
                nsMap["Demo.Bad"] = badList;
                return ws;
            }

            var allMdFiles = new List<string> { mdReader, mdHashMatch, mdSole, mdBound, mdSyntax, mdNs, mdNoFence, mdNoUid, mdMultiSection };
            var ws = MakeWs(allMdFiles);

            // ApiModel with Type target (and duplicate + ExtensionMethod target to cover filter & TryAdd)
            var typeKind = Enum.Parse(apiTargetKindType, "Type");
            var extKind = Enum.Parse(apiTargetKindType, "ExtensionMethod");
            var targetList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(apiTargetType))!;
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReader", "Demo.Core", typeKind, "TokenReader", null));
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReader", "Demo.Core", typeKind, "TokenReader", null));
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReaderExtensions.CreateReader(System.String)", "Demo.Core", extKind, "CreateReader", "Demo.Core.TokenReaderExtensions"));
            var nsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(nsInfoType))!;
            var apiModel = h.New(apiModelType, nsList, targetList);

            var consumerSession = ConsumerApiTestTarget.CreateSession(
                h,
                tempDir,
                libProjects,
                (IDictionary)h.GetObj(ws, "NamespaceProjects")!,
                null);
            var gitState = h.New(gitStateType);
            ((HashSet<string>)h.GetObj(gitState, "Unstaged")!).Add(Path.GetFullPath(mdSole));
            var fullScope = h.New(scopePlanType);
            var packets = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(packetType))!;

            // Lock Helper.cs exclusively so HashFileIfExists hits the UNREADABLE catch branch!
            IList fullInventory;
            using (var lockStream = new FileStream(Path.Combine(srcB, "Helper.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fullInventory = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                    ws, docfxWs, tempDir, fullScope, packets, gitState, null, apiModel, consumerSession)!;
            }

            // 9 files -> mdNoFence skipped; 12 fences total
            h.Equal(12, fullInventory.Count, "full inventory collects all 12 fences");

            // First item must be ChangedPriority=true (mdSole)
            var firstItem = fullInventory[0]!;
            h.True(h.Get<bool>(firstItem, "ChangedPriority"), "dirty file sorted first");
            h.Equal("Demo.Core.SoleType#1", h.Get<string>(firstItem, "ExampleId"), "sole-UID exampleId");
            h.Equal("Demo.Core.SoleType", h.Get<string>(firstItem, "Uid"), "sole-UID uid");
            h.Equal(1, h.Get<int>(firstItem, "FenceOrdinal"), "sole-UID ordinal");
            h.True(h.Get<int>(firstItem, "StartLine") > 0, "StartLine populated");
            h.Equal("standalone-test", h.Get<string>(firstItem, "ExecutionTopology"), "sole-UID matched settings manifest test");
            h.True(h.Get<bool>(firstItem, "ExecutionApplicable"), "ExecutionApplicable true");
            h.Equal(2, h.Get<List<string>>(firstItem, "ApplicableTransports").Count, "ApplicableTransports native+docker");
            h.True(h.Get<string>(firstItem, "SourceSha256").Length == 64, "SourceSha256");
            h.True(h.Get<string>(firstItem, "ClaimSha256").Length == 64, "ClaimSha256");
            h.True(h.Get<string>(firstItem, "DependencySha256").Length == 64, "DependencySha256");
            h.True(h.Get<string>(firstItem, "RecipeSha256").Length == 64, "RecipeSha256");

            // TokenReader#1 has discovered consumer API candidate CreateReader AND invoked it!
            var reader1 = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.TokenReader#1");
            h.True(((IList)h.GetObj(reader1, "ConsumerApiCandidates")!).Count > 0, "consumer API candidates discovered for TokenReader");
            h.True(!string.IsNullOrEmpty(h.GetObj(reader1, "ConsumerApiCandidatesSha256") as string), "ConsumerApiCandidatesSha256 populated");
            h.True(h.Get<HashSet<string>>(reader1, "InvokedConsumerApiIdentities").Count > 0, "CreateReader matched as invoked");

            // PlainModel#1 matched by uid|sourceSha256 -> repository topology; synthesized typeTarget had 0 candidates
            var plainItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.PlainModel#1");
            h.Equal("repository", h.Get<string>(plainItem, "ExecutionTopology"), "PlainModel matched settings by uid|sourceSha256");
            h.Equal<string?>(null, h.GetObj(plainItem, "ConsumerApiCandidatesSha256") as string, "no consumer API candidates for PlainModel");

            // BoundType#1 -> project-bound
            var boundItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.BoundType#1");
            h.Equal("project-bound", h.Get<string>(boundItem, "ExecutionTopology"), "context-bound topology");

            // BrokenType#1 (syntax error) and BrokenType#2 (library) -> library-snippet
            var broken1 = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Bad.BrokenType#1");
            h.Equal("library-snippet", h.Get<string>(broken1, "ExecutionTopology"), "syntax error falls back to library-snippet");

            // Demo.Core#1 (namespace page with TheoryAttribute) -> standalone-test
            var nsItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core#1");
            h.Equal("standalone-test", h.Get<string>(nsItem, "ExecutionTopology"), "namespace page TheoryAttribute standalone-test");

            // Unowned.md (no frontmatter -> uidKey falls back to relFile)
            h.True(fullInventory.Cast<object>().Any(x => h.Get<string>(x, "Uid").EndsWith("Unowned.md", StringComparison.OrdinalIgnoreCase)), "unowned page uses relFile as Uid");

            // 2. Changed-only filtering + UID scope + Project/Overwrite/Namespace scope
            var changedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(mdReader) };
            var changedInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, fullScope, packets, gitState, changedSet, null, null)!;
            h.Equal(2, changedInv.Count, "changedFiles restricts inventory to mdReader's 2 fences");

            // UID scope
            var uidScope = h.New(scopePlanType);
            h.Set(uidScope, "ScopeRestricted", true);
            h.Set(uidScope, "HasUidScope", true);
            ((HashSet<string>)h.GetObj(uidScope, "SelectedExampleIds")!).Add("Demo.Core.TokenReader#1");
            var uidInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, uidScope, packets, gitState, null, null, null)!;
            h.Equal(1, uidInv.Count, "UID scope selects exact example");

            // Project/Namespace/Overwrite scope (non-UID restricted scope)
            var projScope = h.New(scopePlanType);
            h.Set(projScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(projScope, "SelectedNamespaces")!).Add("Demo.Bad");
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.GetFullPath(projAPath));
            var selectedPacket = Activator.CreateInstance(packetType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
            h.Set(selectedPacket, "Project", pCore);
            h.Set(selectedPacket, "NormalizedPath", "src/Demo.Core/Demo.Core.csproj");
            h.Set(selectedPacket, "Selected", true);
            ((List<string>)h.GetObj(selectedPacket, "OverwritePaths")!).Add(".docfx/api/types/Unowned.md");
            packets.Add(selectedPacket);

            // Also include an unselected packet to cover packets.Where(p => p.Selected) false branch
            var unselectedPacket = Activator.CreateInstance(packetType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
            h.Set(unselectedPacket, "Project", pDep);
            h.Set(unselectedPacket, "NormalizedPath", "src/Demo.Dep/Demo.Dep.csproj");
            h.Set(unselectedPacket, "Selected", false);
            packets.Add(unselectedPacket);

            // Scope that excludes Unowned.md (via another scope without overwrite path) to test skip branch
            var narrowScope = h.New(scopePlanType);
            h.Set(narrowScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(narrowScope, "SelectedNamespaces")!).Add("Demo.Bad");
            var narrowPackets = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(packetType))!;
            var narrowInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, narrowScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(2, narrowInv.Count, "narrow namespace scope selects only Demo.Bad fences");

            // Scope matching via selectedOverwritePaths + selectedProjectPaths
            var broadScopedInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, projScope, packets, gitState, null, null, null)!;
            h.True(broadScopedInv.Count >= 8, "project + namespace + overwrite scope includes matching items");

            // 3. Invalid settings/manifest JSON + missing settings/manifest files
            File.WriteAllText(settingsPath, "{ broken json");
            File.WriteAllText(manifestPath, "{ broken json");
            var corruptInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, corruptInv.Count, "corrupt settings/manifest ignored gracefully");

            File.WriteAllText(settingsPath, "{}");
            File.WriteAllText(manifestPath, "{}");
            var noExamplesArrInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, noExamplesArrInv.Count, "settings/manifest without examples array ignored gracefully");

            File.Delete(settingsPath);
            File.Delete(manifestPath);
            var noFilesInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, noFilesInv.Count, "missing settings/manifest files handled gracefully");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
