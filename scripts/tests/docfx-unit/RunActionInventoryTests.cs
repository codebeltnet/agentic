using System.Text.Json;

internal static class RunActionInventoryTests
{
    public static string CreateRepository(string root)
    {
        var repo = Path.Combine(root, "inventory");
        RunActionTarget.Write(repo, "docfx.json", """
            {
              "metadata": [ { "src": [ { "files": [ "src/Demo.Core/Demo.Core.csproj" ] } ], "dest": "api", "properties": { "TargetFramework": "net8.0" } } ],
              "build": { "content": [ { "files": [ "docs/*.md", "api/*.md" ] } ], "overwrite": [ { "files": [ "api/*.md" ] } ], "dest": "_site" }
            }
            """);
        RunActionTarget.Write(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Demo.Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><Version>2.1.0</Version></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" /></ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Widget.cs", """
            namespace Demo.Core;
            public class Widget { public string Name { get; set; } = "w"; }
            public static class WidgetExtensions { public static Widget Tune(this Widget widget) => widget; }
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Sample.cs", "using Demo.Core;\n\nvar widget = new Widget().Tune();\nSystem.Console.WriteLine(widget.Name);\n");
        RunActionTarget.Write(repo, "api/Widget.md", """
            ---
            uid: Demo.Core.Widget
            example:
              - *content
            ---

            ```csharp
            using Demo.Core;
            var widget = new Widget();
            System.Console.WriteLine(widget.Name);
            ```

            ```csharp
            // docfx-context: src/Demo.Core/Demo.Core.csproj
            // docfx-source: src/Demo.Core/Sample.cs
            var widget = new Widget().Tune();
            System.Console.WriteLine(widget.Name);
            ```

            ```csharp
            // docfx-context: src/Demo.Core/Demo.Core.csproj
            var broken = true;
            ```
            """);
        RunActionTarget.Write(repo, "api/Tune.md", """
            ---
            uid: Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)
            example:
              - *content
            ---

            ```csharp
            using Demo.Core;
            public class Demo
            {
                public Widget Run() => new Widget().Tune();
            }
            ```
            """);
        RunActionTarget.Write(repo, "docs/tests.md", """
            # Tests

            <!-- docfx-run-actions:start -->
            <!-- docfx-run-actions:end -->

            ```csharp
            using Xunit;
            public class WidgetTests { [Fact] public void Works() => Assert.True(true); }
            ```

            ```csharp
            using Xunit;
            public class BrokenTests { [Fact] public void Works() => Missing.Call(); }
            ```

            ```csharp
            var unterminated = ;
            ```
            """);
        RunActionTarget.Write(repo, "docs/theories.md", """
            # Theories

            ```csharp
            using Xunit;
            public class A { [Theory] public void T(int x) => Assert.True(x > 0); }
            ```

            ```csharp
            using Xunit;
            public class B { [FactAttribute] public void F() => Assert.True(true); }
            ```

            ```csharp
            using Xunit;
            public class C { [TheoryAttribute] public void T(int x) => Assert.True(x > 0); }
            ```
            """);
        return repo;
    }

    public static (int ExitCode, string Output) Inventory(DocfxTestHost h, string repo, params string[] extra)
    {
        var validator = h.Type("DocfxValidator");
        var exit = 0;
        var output = h.CaptureConsoleOut(() =>
            exit = (int)h.InvokeStatic(validator, "Run", new object?[] { new[] { "--repo-root", repo, "--run-action-inventory" }.Concat(extra).ToArray() })!);
        return (exit, output);
    }

    private static string Normalize(string json, string repo) =>
        json.Replace(JsonSerializer.Serialize(repo)[1..^1], "<repo>", StringComparison.Ordinal)
            .Replace("\\\\", "/", StringComparison.Ordinal)
            .ReplaceLineEndings("\n")
            .Trim();

    private const string ExpectedAll = """
        {
          "config": "<repo>/docfx.json",
          "examples": [
            {
              "file": "<repo>/api/Tune.md",
              "startLine": 7,
              "endLine": 13,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 1,
              "exampleId": "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)#1",
              "code": "using Demo.Core;\npublic class Demo\n{\n    public Widget Run() =\u003E new Widget().Tune();\n}\n",
              "uid": "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)",
              "standalone": false,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "1A83B39CE611F05D6F2B6C648EB462F703BCA5A42D7DB31EB583A63BC222C9C2",
              "whitespaceSha256": "1A83B39CE611F05D6F2B6C648EB462F703BCA5A42D7DB31EB583A63BC222C9C2",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [
                "Demo.Core"
              ],
              "classification": {
                "category": "wrapper-clean",
                "reasonCode": "clean-wrapper-entry-method",
                "convertible": true,
                "suggestedMode": "console",
                "entryPoint": {
                  "type": "Demo",
                  "method": "Run",
                  "isStatic": false,
                  "isAsync": false,
                  "returnType": "Widget",
                  "hasReturnValue": true
                },
                "blockingConstruct": "public class Demo",
                "blockingLine": 2,
                "candidateSource": "using Demo.Core;\nusing System;\n\nConsole.WriteLine(new Widget().Tune());"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 7,
              "endLine": 11,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#1",
              "code": "using Demo.Core;\nvar widget = new Widget();\nSystem.Console.WriteLine(widget.Name);\n",
              "uid": "Demo.Core.Widget",
              "standalone": true,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "D0539EE104E4A26D3DE386764D04201C1371E392E6559F5E2CC4A33B982EEF41",
              "whitespaceSha256": "D0539EE104E4A26D3DE386764D04201C1371E392E6559F5E2CC4A33B982EEF41",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [
                "Demo.Core"
              ],
              "classification": {
                "category": "top-level",
                "reasonCode": "top-level-statements",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "using Demo.Core;\nvar widget = new Widget();\nSystem.Console.WriteLine(widget.Name);"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 13,
              "endLine": 18,
              "fileFenceOrdinal": 2,
              "fenceOrdinal": 2,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#2",
              "code": "// docfx-context: src/Demo.Core/Demo.Core.csproj\n// docfx-source: src/Demo.Core/Sample.cs\nvar widget = new Widget().Tune();\nSystem.Console.WriteLine(widget.Name);\n",
              "uid": "Demo.Core.Widget",
              "source": "<repo>/src/Demo.Core/Sample.cs",
              "project": "<repo>/src/Demo.Core/Demo.Core.csproj",
              "standalone": true,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "05D5A94B75D3279979DDA1933C42EA8BFB8F5307C14506AA99F6B43D5DC31F86",
              "whitespaceSha256": "05D5A94B75D3279979DDA1933C42EA8BFB8F5307C14506AA99F6B43D5DC31F86",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [],
              "classification": {
                "category": "top-level",
                "reasonCode": "top-level-statements",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "var widget = new Widget().Tune();\nSystem.Console.WriteLine(widget.Name);"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 20,
              "endLine": 23,
              "fileFenceOrdinal": 3,
              "fenceOrdinal": 3,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#3",
              "code": "// docfx-context: src/Demo.Core/Demo.Core.csproj\nvar broken = true;\n",
              "uid": "Demo.Core.Widget",
              "contextError": "Use exactly two leading lines: // docfx-context: \u003Crepo-relative.csproj\u003E and // docfx-source: \u003Crepo-relative.cs\u003E. Both files must exist; this is source-backed compilation, not a skip marker.",
              "standalone": true,
              "eligible": true,
              "isTest": false,
              "sourceSha256": "B8AD469F025476F1F7C745399C5ECCAA654160EA41E3393191834A4DC9AC35E0",
              "whitespaceSha256": "B8AD469F025476F1F7C745399C5ECCAA654160EA41E3393191834A4DC9AC35E0",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "top-level-program",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "// docfx-context: src/Demo.Core/Demo.Core.csproj\nvar broken = true;"
              },
              "dependencies": {
                "dependsOn": [],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/tests.md",
              "startLine": 6,
              "endLine": 9,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 3,
              "exampleId": "docs/tests.md#1",
              "code": "using Xunit;\npublic class WidgetTests { [Fact] public void Works() =\u003E Assert.True(true); }\n",
              "standalone": false,
              "eligible": true,
              "isTest": true,
              "sourceSha256": "1A34DA627542EB1E20EF439D7AFEFE4C29453C9B79144D1EE51AE457E10BF200",
              "whitespaceSha256": "1A34DA627542EB1E20EF439D7AFEFE4C29453C9B79144D1EE51AE457E10BF200",
              "ownerProjects": [],
              "imports": [
                "Xunit"
              ],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "xunit-test",
                "convertible": true,
                "suggestedMode": "test",
                "candidateSource": "using Xunit;\npublic class WidgetTests { [Fact] public void Works() =\u003E Assert.True(true); }"
              },
              "dependencies": {
                "dependsOn": [
                  "xunit.v3@4.0.3"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/tests.md",
              "startLine": 11,
              "endLine": 14,
              "fileFenceOrdinal": 2,
              "fenceOrdinal": 2,
              "fenceCountOnUid": 3,
              "exampleId": "docs/tests.md#2",
              "code": "using Xunit;\npublic class BrokenTests { [Fact] public void Works() =\u003E Missing.Call(); }\n",
              "standalone": false,
              "eligible": false,
              "isTest": true,
              "sourceSha256": "6F9CCBE8618ED2247A3FEC776FA006E8FCB9B96F2E48274FA8AAC62E6E300D84",
              "whitespaceSha256": "6F9CCBE8618ED2247A3FEC776FA006E8FCB9B96F2E48274FA8AAC62E6E300D84",
              "ownerProjects": [],
              "imports": [
                "Xunit"
              ],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "xunit-test",
                "convertible": true,
                "suggestedMode": "test",
                "candidateSource": "using Xunit;\npublic class BrokenTests { [Fact] public void Works() =\u003E Missing.Call(); }"
              },
              "dependencies": {
                "dependsOn": [
                  "xunit.v3@4.0.3"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/tests.md",
              "startLine": 16,
              "endLine": 18,
              "fileFenceOrdinal": 3,
              "fenceOrdinal": 3,
              "fenceCountOnUid": 3,
              "exampleId": "docs/tests.md#3",
              "code": "var unterminated = ;\n",
              "standalone": false,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "B688A60B53FF0A6E87FDAD5998C5D506475356228BC97784974D3B7FFCE66A0B",
              "whitespaceSha256": "B688A60B53FF0A6E87FDAD5998C5D506475356228BC97784974D3B7FFCE66A0B",
              "ownerProjects": [],
              "imports": [],
              "classification": {
                "category": "syntax-error",
                "reasonCode": "syntax-error",
                "convertible": false,
                "suggestedMode": "console",
                "blockingConstruct": "Invalid expression term \u0027;\u0027",
                "blockingLine": 1,
                "manualHarness": "Fix the C# syntax error or supply a complete compilable example."
              },
              "dependencies": {
                "dependsOn": [],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/theories.md",
              "startLine": 3,
              "endLine": 6,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 3,
              "exampleId": "docs/theories.md#1",
              "code": "using Xunit;\npublic class A { [Theory] public void T(int x) =\u003E Assert.True(x \u003E 0); }\n",
              "standalone": false,
              "eligible": true,
              "isTest": true,
              "sourceSha256": "7AFE82E82716CBDF05B98CDDB61D80C6547AE3F6E14AA40AE6D0B9DB6047DCE5",
              "whitespaceSha256": "7AFE82E82716CBDF05B98CDDB61D80C6547AE3F6E14AA40AE6D0B9DB6047DCE5",
              "ownerProjects": [],
              "imports": [
                "Xunit"
              ],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "xunit-test",
                "convertible": true,
                "suggestedMode": "test",
                "candidateSource": "using Xunit;\npublic class A { [Theory] public void T(int x) =\u003E Assert.True(x \u003E 0); }"
              },
              "dependencies": {
                "dependsOn": [
                  "xunit.v3@4.0.3"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/theories.md",
              "startLine": 8,
              "endLine": 11,
              "fileFenceOrdinal": 2,
              "fenceOrdinal": 2,
              "fenceCountOnUid": 3,
              "exampleId": "docs/theories.md#2",
              "code": "using Xunit;\npublic class B { [FactAttribute] public void F() =\u003E Assert.True(true); }\n",
              "standalone": false,
              "eligible": true,
              "isTest": true,
              "sourceSha256": "AC4A46B3840B7D26747D87A67AA7B5E70E2C212E34C76F6A3925B0BDFCEB6CC5",
              "whitespaceSha256": "AC4A46B3840B7D26747D87A67AA7B5E70E2C212E34C76F6A3925B0BDFCEB6CC5",
              "ownerProjects": [],
              "imports": [
                "Xunit"
              ],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "xunit-test",
                "convertible": true,
                "suggestedMode": "test",
                "candidateSource": "using Xunit;\npublic class B { [FactAttribute] public void F() =\u003E Assert.True(true); }"
              },
              "dependencies": {
                "dependsOn": [
                  "xunit.v3@4.0.3"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/docs/theories.md",
              "startLine": 13,
              "endLine": 16,
              "fileFenceOrdinal": 3,
              "fenceOrdinal": 3,
              "fenceCountOnUid": 3,
              "exampleId": "docs/theories.md#3",
              "code": "using Xunit;\npublic class C { [TheoryAttribute] public void T(int x) =\u003E Assert.True(x \u003E 0); }\n",
              "standalone": false,
              "eligible": true,
              "isTest": true,
              "sourceSha256": "B9F7F9E236F7AC662ED208E537CA31E15286889FB283AAC389F135D0B80B033B",
              "whitespaceSha256": "B9F7F9E236F7AC662ED208E537CA31E15286889FB283AAC389F135D0B80B033B",
              "ownerProjects": [],
              "imports": [
                "Xunit"
              ],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "xunit-test",
                "convertible": true,
                "suggestedMode": "test",
                "candidateSource": "using Xunit;\npublic class C { [TheoryAttribute] public void T(int x) =\u003E Assert.True(x \u003E 0); }"
              },
              "dependencies": {
                "dependsOn": [
                  "xunit.v3@4.0.3"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            }
          ],
          "associatedPages": [
            "<repo>/docs/tests.md"
          ],
          "projects": [
            {
              "path": "src/Demo.Core/Demo.Core.csproj",
              "packageId": "Demo.Core",
              "assemblyName": "Demo.Core",
              "targetFrameworks": [
                "net8.0"
              ],
              "isPackable": true,
              "version": "2.1.0",
              "sdk": "Microsoft.NET.Sdk",
              "metadataFrameworks": [
                "net8.0"
              ],
              "buildInputs": [
                "Directory.Packages.props"
              ]
            }
          ],
          "warnings": []
        }
        """;

    private const string ExpectedSelected = """
        {
          "config": "<repo>/docfx.json",
          "selectedUids": [
            "Demo.Core.Widget",
            "Demo.Core.Widget#2",
            "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)"
          ],
          "examples": [
            {
              "file": "<repo>/api/Tune.md",
              "startLine": 7,
              "endLine": 13,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 1,
              "exampleId": "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)#1",
              "code": "using Demo.Core;\npublic class Demo\n{\n    public Widget Run() =\u003E new Widget().Tune();\n}\n",
              "uid": "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)",
              "standalone": false,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "1A83B39CE611F05D6F2B6C648EB462F703BCA5A42D7DB31EB583A63BC222C9C2",
              "whitespaceSha256": "1A83B39CE611F05D6F2B6C648EB462F703BCA5A42D7DB31EB583A63BC222C9C2",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [
                "Demo.Core"
              ],
              "classification": {
                "category": "wrapper-clean",
                "reasonCode": "clean-wrapper-entry-method",
                "convertible": true,
                "suggestedMode": "console",
                "entryPoint": {
                  "type": "Demo",
                  "method": "Run",
                  "isStatic": false,
                  "isAsync": false,
                  "returnType": "Widget",
                  "hasReturnValue": true
                },
                "blockingConstruct": "public class Demo",
                "blockingLine": 2,
                "candidateSource": "using Demo.Core;\nusing System;\n\nConsole.WriteLine(new Widget().Tune());"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 7,
              "endLine": 11,
              "fileFenceOrdinal": 1,
              "fenceOrdinal": 1,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#1",
              "code": "using Demo.Core;\nvar widget = new Widget();\nSystem.Console.WriteLine(widget.Name);\n",
              "uid": "Demo.Core.Widget",
              "standalone": true,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "D0539EE104E4A26D3DE386764D04201C1371E392E6559F5E2CC4A33B982EEF41",
              "whitespaceSha256": "D0539EE104E4A26D3DE386764D04201C1371E392E6559F5E2CC4A33B982EEF41",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [
                "Demo.Core"
              ],
              "classification": {
                "category": "top-level",
                "reasonCode": "top-level-statements",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "using Demo.Core;\nvar widget = new Widget();\nSystem.Console.WriteLine(widget.Name);"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 13,
              "endLine": 18,
              "fileFenceOrdinal": 2,
              "fenceOrdinal": 2,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#2",
              "code": "// docfx-context: src/Demo.Core/Demo.Core.csproj\n// docfx-source: src/Demo.Core/Sample.cs\nvar widget = new Widget().Tune();\nSystem.Console.WriteLine(widget.Name);\n",
              "uid": "Demo.Core.Widget",
              "source": "<repo>/src/Demo.Core/Sample.cs",
              "project": "<repo>/src/Demo.Core/Demo.Core.csproj",
              "standalone": true,
              "eligible": false,
              "isTest": false,
              "sourceSha256": "05D5A94B75D3279979DDA1933C42EA8BFB8F5307C14506AA99F6B43D5DC31F86",
              "whitespaceSha256": "05D5A94B75D3279979DDA1933C42EA8BFB8F5307C14506AA99F6B43D5DC31F86",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [],
              "classification": {
                "category": "top-level",
                "reasonCode": "top-level-statements",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "var widget = new Widget().Tune();\nSystem.Console.WriteLine(widget.Name);"
              },
              "dependencies": {
                "dependsOn": [
                  "Demo.Core@2.1.0"
                ],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [
                  {
                    "type": "Widget",
                    "namespace": "Demo.Core",
                    "package": "Demo.Core",
                    "project": "src/Demo.Core/Demo.Core.csproj",
                    "packable": true,
                    "version": "2.1.0"
                  }
                ],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            },
            {
              "file": "<repo>/api/Widget.md",
              "startLine": 20,
              "endLine": 23,
              "fileFenceOrdinal": 3,
              "fenceOrdinal": 3,
              "fenceCountOnUid": 3,
              "exampleId": "Demo.Core.Widget#3",
              "code": "// docfx-context: src/Demo.Core/Demo.Core.csproj\nvar broken = true;\n",
              "uid": "Demo.Core.Widget",
              "contextError": "Use exactly two leading lines: // docfx-context: \u003Crepo-relative.csproj\u003E and // docfx-source: \u003Crepo-relative.cs\u003E. Both files must exist; this is source-backed compilation, not a skip marker.",
              "standalone": true,
              "eligible": true,
              "isTest": false,
              "sourceSha256": "B8AD469F025476F1F7C745399C5ECCAA654160EA41E3393191834A4DC9AC35E0",
              "whitespaceSha256": "B8AD469F025476F1F7C745399C5ECCAA654160EA41E3393191834A4DC9AC35E0",
              "ownerProjects": [
                "src/Demo.Core/Demo.Core.csproj"
              ],
              "imports": [],
              "classification": {
                "category": "already-standalone",
                "reasonCode": "top-level-program",
                "convertible": true,
                "suggestedMode": "console",
                "candidateSource": "// docfx-context: src/Demo.Core/Demo.Core.csproj\nvar broken = true;"
              },
              "dependencies": {
                "dependsOn": [],
                "sdk": "Microsoft.NET.Sdk",
                "frameworkReferences": [],
                "typeOwnership": [],
                "missingPackages": [],
                "ambiguousTypes": [],
                "unresolvedUsings": [],
                "unversionedPackages": [],
                "preflightPassed": true,
                "errors": []
              }
            }
          ],
          "associatedPages": [
            "<repo>/docs/tests.md"
          ],
          "projects": [
            {
              "path": "src/Demo.Core/Demo.Core.csproj",
              "packageId": "Demo.Core",
              "assemblyName": "Demo.Core",
              "targetFrameworks": [
                "net8.0"
              ],
              "isPackable": true,
              "version": "2.1.0",
              "sdk": "Microsoft.NET.Sdk",
              "metadataFrameworks": [
                "net8.0"
              ],
              "buildInputs": [
                "Directory.Packages.props"
              ]
            }
          ],
          "warnings": []
        }
        """;

    private const string ExpectedInvalid = """
        {
          "config": "<repo>/docfx.json",
          "error": "UID_SELECTOR_NOT_FOUND",
          "errors": [
            {
              "code": "UID_SELECTOR_NOT_FOUND",
              "message": "UID selector \u0027Nope.Missing\u0027 did not match any public API UID or authored DocFX overwrite UID."
            }
          ],
          "examples": [],
          "associatedPages": [],
          "projects": [],
          "warnings": []
        }
        """;

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-inventory");
        try
        {
            var repo = CreateRepository(root);
            var all = Inventory(h, repo);
            h.Equal(0, all.ExitCode, "inventory exit code");
            h.Equal(ExpectedAll.ReplaceLineEndings("\n"), Normalize(all.Output, repo), "full run-action inventory");
            var selected = Inventory(h, repo, "--uid", "Demo.Core.Widget#2", "--uid", "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)", "--uid", "Demo.Core.Widget");
            h.Equal(0, selected.ExitCode, "selected inventory exit code");
            h.Equal(ExpectedSelected.ReplaceLineEndings("\n"), Normalize(selected.Output, repo), "inventory restricted by example and UID selectors");
            var invalid = Inventory(h, repo, "--uid", "Nope.Missing");
            h.Equal(2, invalid.ExitCode, "unknown selector exits with invalid arguments");
            h.Equal(ExpectedInvalid.ReplaceLineEndings("\n"), Normalize(invalid.Output, repo), "unknown selector reports the selector error");
            QualifiedTestAttributeEligibility(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Regression: [FactAttribute] and [TheoryAttribute] examples are tests, so they receive the same eligibility as [Fact] and [Theory].
    private static void QualifiedTestAttributeEligibility(DocfxTestHost h, string root)
    {
        var platformPaths = RunActionTarget.PlatformAssemblyPaths();
        var platformReferences = RunActionTarget.Call(h, "CreatePlatformReferences", (object)platformPaths);
        var index = RunActionTarget.BuildIndex(h, root, RunActionTarget.ProjectInfoList(h), platformPaths, null);
        (bool IsTest, bool Eligible) Analyze(string attribute)
        {
            var analysis = RunActionTarget.Call(h, "AnalyzeExample",
                $"using Xunit;\npublic class C {{ [{attribute}] public void M(int x) => Assert.True(x >= 0); }}\n", null, platformReferences, index)!;
            return (h.Get<bool>(analysis, "IsTest"), h.Get<bool>(analysis, "Eligible"));
        }

        foreach (var (shortName, longName) in new[] { ("Fact", "FactAttribute"), ("Theory", "TheoryAttribute") })
        {
            var expected = Analyze(shortName);
            h.Equal((true, true), expected, $"[{shortName}] example is an eligible test");
            h.Equal(expected, Analyze(longName), $"[{longName}] example receives the same test eligibility as [{shortName}]");
        }
    }
}
