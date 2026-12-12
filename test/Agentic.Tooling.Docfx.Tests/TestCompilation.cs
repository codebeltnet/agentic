using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>In-memory Roslyn compilations over the running framework's reference assemblies.</summary>
internal static class TestCompilation
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> FrameworkReferences = new(() =>
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => Path.GetFileName(path) is var name
                && (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) || name is "netstandard.dll" or "mscorlib.dll")
                && seen.Add(name)
                && File.Exists(path))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
    });

    public static SyntaxTree Parse(string code, string path = "Test.cs") => CSharpSyntaxTree.ParseText(code, path: path);

    public static CSharpCompilation Create(string assemblyName, IEnumerable<SyntaxTree> trees, bool isConsole = false, IEnumerable<MetadataReference>? extraReferences = null) =>
        CSharpCompilation.Create(assemblyName, trees, [.. FrameworkReferences.Value, .. extraReferences ?? []],
            new CSharpCompilationOptions(isConsole ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));

    /// <summary>Compiles <paramref name="code"/> into a library at <paramref name="path"/>.</summary>
    public static string EmitLibrary(string path, string assemblyName, string code, params string[] referencePaths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var result = Create(assemblyName, [Parse(code)], extraReferences: referencePaths.Select(r => MetadataReference.CreateFromFile(r))).Emit(path);
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        }

        return path;
    }
}
