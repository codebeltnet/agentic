using Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// One repository exercising evaluated MSBuild semantics: conditional properties, central package management, multi-targeting,
/// project references, Web SDK, executable and tool packability, dynamic versioning, and projects MSBuild cannot evaluate (which
/// force the per-project retry and the static XML fallback). Real MSBuild evaluates it once for every test that shares it.
/// </summary>
public sealed class MsBuildRepositoryFixture : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly Lazy<Dictionary<string, EvaluatedProjectMetadata>> _evaluated;
    private readonly Lazy<RunActionDependencyIndex> _dependencyIndex;

    public MsBuildRepositoryFixture()
    {
        Repo = CreateRepository(_root.Path);
        Projects = Directory.GetFiles(Repo, "*.csproj", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        // A missing path and a duplicate are dropped before MSBuild runs.
        _evaluated = new(() => DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(Repo,
            [.. Projects, Path.Combine(Repo, "missing", "Missing.csproj"), Projects[0]], null, RealMsBuild.Run));
        _dependencyIndex = new(BuildDependencyIndex);
    }

    public string Root => _root.Path;

    public string Repo { get; }

    public IReadOnlyList<string> Projects { get; }

    /// <summary>Batch evaluation of every project, which fails on the unloadable ones and is retried per project.</summary>
    internal Dictionary<string, EvaluatedProjectMetadata> Evaluated => _evaluated.Value;

    /// <summary>
    /// The run-action dependency index over the repository, from evaluated metadata, the static fallback and source declarations,
    /// with the running framework's platform assemblies plus an unloadable file and an assembly declaring a global-namespace type.
    /// </summary>
    internal RunActionDependencyIndex DependencyIndex => _dependencyIndex.Value;

    public static string[] PlatformAssemblyPaths() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
            .ToArray();

    private RunActionDependencyIndex BuildDependencyIndex()
    {
        List<ProjectInfo> discovered =
        [
            DocfxProjectInputs.ReadProject(Path.Combine(Repo, "src", "Demo.Core", "Demo.Core.csproj")),
            DocfxProjectInputs.ReadProject(Path.Combine(Repo, "tests", "Demo.Core.Tests", "Demo.Core.Tests.csproj")),
            DocfxProjectInputs.ReadProject(Path.Combine(Repo, "tests", "Broken.Tests", "Broken.Tests.csproj")),
            DocfxProjectInputs.ReadProject(Path.Combine(Repo, "tests", "Demo.Helpers", "Demo.Helpers.csproj")),
        ];
        var bogus = Write(Root, "platform/System.Bogus.dll", "not an assembly");
        var globalTypes = Path.Combine(Root, "platform", "System.GlobalTypes.dll");
        using (var stream = File.Create(globalTypes))
        {
            var emit = TestCompilation.Create("System.GlobalTypes", [TestCompilation.Parse("public class GlobalPlatformType { } namespace System.GlobalTypes { public class Scoped { } }")]).Emit(stream);
            if (!emit.Success)
            {
                throw new InvalidOperationException("The platform test assembly did not compile.");
            }
        }

        // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory.
        // The file declares nothing, so the index is the same either way.
        var locked = Write(Repo, "src/Demo.Dynamic/Locked.cs", "// no declarations");
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            return DocfxRunActionDependencies.BuildRunActionDependencyIndex(Repo, discovered, [.. PlatformAssemblyPaths(), bogus, globalTypes], null, RealMsBuild.Run);
        }
    }

    public string Project(string fileName) => Projects.Single(p => Path.GetFileName(p) == fileName);

    public void Dispose() => _root.Dispose();

    internal static string Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        return path;
    }

    private static string CreateRepository(string root)
    {
        var repo = Path.Combine(root, "repo");
        Write(repo, "Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(MSBuildProjectName)' == 'Hidden.Lib'">
                <IsPackable>false</IsPackable>
              </PropertyGroup>
            </Project>
            """);
        Write(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageVersion Include="MinVer" Version="6.0.0" />
                <PackageVersion Include="Demo.External.Client" Version="2.5.0" />
                <PackageVersion Include="NoVersion" />
              </ItemGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Core/Demo.Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
                <Version>3.1.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" />
                <PackageReference Include="Unpinned.Package" />
                <PackageReference Include="Newtonsoft.Json" />
                <PackageReference Include="Net8.Only" Condition="'$(TargetFramework)' == 'net8.0'" />
              </ItemGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Core/Widget.cs", """
            namespace Demo.Core
            {
                public class Widget { }
                internal class Hidden { }
                public static class WidgetExtensions
                {
                    public static Widget Tune(this Widget widget) => widget;
                    public static Widget Tune(this Widget widget, int level) => widget;
                    internal static Widget Secret(this Widget widget) => widget;
                    public static Widget Create() => new Widget();
                    public static Widget Plain(Widget widget) => widget;
                }
                public sealed class NotStatic { public static Widget Tune(this Widget widget) => widget; }
                public class Timer { }
                namespace Nested { public enum Mode { A } }
            }
            public class GlobalThing { }
            """);
        Write(repo, "src/Demo.Core/Widget.g.cs", "namespace Demo.Generated { public class Skipped { } }");
        Write(repo, "src/Demo.Web/Demo.Web.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Demo.Core\Demo.Core.csproj" /></ItemGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Web/Endpoint.cs", "namespace Demo.Web; public class Endpoint { }");
        Write(repo, "src/Demo.Web/UiWidget.cs", "namespace Demo.Web.Ui; public class Widget { }");
        Write(repo, "src/Demo.Aspire/Demo.Aspire.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><PackageId>Demo.Aspire.Package</PackageId><AssemblyName>Demo.Aspire.Runtime</AssemblyName></PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <PackageReference Include="Demo.External.Client" />
                <PackageReference Include="Newtonsoft.Json" VersionOverride="12.0.1" Version="12.0.1" />
                <PackageReference Include="System.CommandLine" Version="2.0.0" />
                <PackageReference Include="xunit.v3.assert" Version="4.0.3" />
                <PackageReference Include="Demo.Core" Version="3.0.0" />
              </ItemGroup>
            </Project>
            """);
        Write(repo, "src/Hidden.Lib/Hidden.Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Hidden.Lib/Secret.cs", "namespace Demo.Core; public class Secret { }");
        Write(repo, "src/Hidden.Lib/Vault.cs", "namespace Secret { public class Vault { } }");
        Write(repo, "src/Demo.Tool/Demo.Tool.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Cli/Demo.Cli.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>WinExe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Packed/Demo.Packed.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><IsPackable>true</IsPackable></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Versioned/Demo.Versioned.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><Version>1.0.0</Version></PropertyGroup>
              <ItemGroup><PackageReference Include="MinVer" /></ItemGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Dynamic/Demo.Dynamic.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Nerdbank.GitVersioning" /></ItemGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Dynamic/Clock.cs", "namespace Demo.Dynamic; public class Clock { }");
        Write(repo, "src/Demo.Aspire/AspireHost.cs", "namespace Demo.Aspire; public class AspireHost { }");
        Write(repo, "src/Demo.Spec/Demo.Spec.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Spec/Directory.Build.props", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        Write(repo, "tests/Demo.Helpers/Demo.Helpers.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Suffixed/Demo.Suffixed.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><PackageVersion>1.0.0</PackageVersion><VersionSuffix>rc</VersionSuffix></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Default/Demo.Default.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Default/Directory.Build.targets", """
            <Project><PropertyGroup><VersionPrefix>1.0.0</VersionPrefix></PropertyGroup></Project>
            """);
        Write(repo, "tests/Demo.Core.Tests/Demo.Core.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
            </Project>
            """);
        Write(repo, "tests/Demo.Core.Tests/CoreTests.cs", "namespace Demo.Core.Tests; public class CoreTests { }");

        // Unevaluable projects use the static fallback.
        Write(repo, "src/legacy/Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(X)' == 'y'"><Version>9.0.0</Version></PropertyGroup>
              <PropertyGroup>
                <Version>4.0.0</Version>
                <Version>$(Computed)</Version>
                <IsPackable>true</IsPackable>
                <IsPackable>unknown</IsPackable>
              </PropertyGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Directory.Packages.props", """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Legacy.Central" Version="7.0.0" />
                <PackageVersion Include="Legacy.NoVersion" />
                <PackageVersion Version="1.0.0" />
                <PackageVersion Include="" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Broken.Sdk/Broken.Sdk.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <PackageId>Legacy.Broken</PackageId>
                <IsPackable Condition="'$(X)' == 'y'">false</IsPackable>
                <PackAsTool Condition="'$(X)' == 'y'">true</PackAsTool>
                <PackAsTool>maybe</PackAsTool>
                <OutputType Condition="'$(X)' == 'y'">Exe</OutputType>
                <OutputType>Library</OutputType>
                <Version Condition="'$(X)' == 'y'">8.0.0</Version>
                <PackageVersion>5.0.0</PackageVersion>
                <VersionPrefix>$(Computed)</VersionPrefix>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Legacy.Central" />
                <PackageReference Include="Legacy.Attribute" Version="1.2.3" />
                <PackageReference Include="Legacy.Element"><Version>4.5.6</Version></PackageReference>
                <PackageReference Include="Legacy.Unknown" />
                <PackageReference Version="0.0.1" />
                <ProjectReference Include="..\..\Demo.Core\Demo.Core.csproj" />
                <ProjectReference Include="" />
                <ProjectReference />
                <FrameworkReference Include="Microsoft.WindowsDesktop.App" />
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <FrameworkReference />
              </ItemGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Broken.Sdk/Broken.cs", "namespace Legacy; public static class LegacyExtensions { public static int Twice(this int x) => x * 2; }");
        Write(repo, "src/legacy/Broken.Tool/Broken.Tool.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Broken.Explicit/Broken.Explicit.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>WinExe</OutputType><IsPackable>false</IsPackable><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Broken.Explicit/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net7.0</TargetFramework></PropertyGroup></Project>");
        Write(repo, "src/legacy/Broken.ToolPack/Broken.ToolPack.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/legacy/Broken.Element/Broken.Element.csproj", """
            <Project>
              <Sdk Name="Does.Not.Exist.Sdk" />
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Element/Demo.Element.csproj", """
            <Project>
              <Sdk Name="Microsoft.NET.Sdk" />
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(repo, "src/Demo.Element/Partial.cs", """
            namespace Demo.Element
            {
                public partial class Gauge { }
                public static class GaugeExtensions { public static Demo.Core.Widget Tune(this Gauge gauge) => null!; }
            }
            namespace Demo.Element.Other
            {
                public static class MoreGaugeExtensions { public static Demo.Core.Widget Tune(this Demo.Element.Gauge gauge, int level) => null!; }
            }
            """);
        Write(repo, "src/Demo.Element/Partial2.cs", "namespace Demo.Element { public partial class Gauge { } }");
        Write(repo, "src/legacy/Malformed/Malformed.csproj", "<Project><PropertyGroup>");
        Write(repo, "src/legacy/Malformed/Directory.Build.props", "<Project>");
        Write(repo, "src/legacy/Malformed/Directory.Packages.props", "<Project>");
        Write(repo, "tests/Broken.Tests/Broken.Tests.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><IsPackable>true</IsPackable></PropertyGroup>
            </Project>
            """);
        return repo;
    }
}

/// <summary>The tests that evaluate <see cref="MsBuildRepositoryFixture"/> share one instance of it.</summary>
[CollectionDefinition(Name)]
public sealed class MsBuildRepositoryCollection : ICollectionFixture<MsBuildRepositoryFixture>
{
    public const string Name = "MSBuild repository";
}

/// <summary>Runs MSBuild through the validator's own process runner, with only MSBuild evaluation authorized.</summary>
internal static class RealMsBuild
{
    private static readonly DocfxProcessRunner Runner = new([ProcessPermission.MsBuildEval], TimeSpan.FromMinutes(5), quietProgress: true);

    public static MsBuildProcessResult Run(string arguments, string workingDirectory) => Runner.RunMsBuild(arguments, workingDirectory);
}
