namespace Agentic.Tooling;

/// <summary>
/// Finds the repository a command works on: the explicit root, or the nearest ancestor of the current directory that
/// holds the CI validation workflow, so <c>dotnet run --project tooling/src/Agentic.Tooling -- &lt;command&gt;</c> works
/// from anywhere inside a clone.
/// </summary>
internal static class RepositoryLocator
{
    public static string Resolve(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitRoot));
        }

        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".github", "workflows", "validate-skill-templates.yml")))
            {
                return directory.FullName;
            }
        }

        throw new ArgumentException("Run from inside the repository or pass --repository-root.");
    }
}
