namespace Agentic.Tooling.Validation;

/// <summary>
/// Shared helpers are vendored into every skill that needs them, so each skill stays self-contained. One canonical source
/// owns each helper, and every other tracked file with the helper's name must match it after line-ending normalization.
/// Copies are discovered rather than listed, so a new copy is checked from the moment it is added.
/// </summary>
internal static class VendoredSourceValidation
{
    /// <summary>Each vendored helper's file name and the canonical source that owns it.</summary>
    internal static IReadOnlyDictionary<string, string> Canonical { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ExecutableResolver.cs"] = "tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs",
        ["PrivateCacheDirectory.cs"] = "tooling/src/Agentic.Tooling/Execution/PrivateCacheDirectory.cs",
        ["ProgressFile.cs"] = "tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs",
        ["ProgressWriter.cs"] = "tooling/src/Agentic.Tooling/Diagnostics/ProgressWriter.cs",
        ["windows-owned-process.cs"] = "scripts/eval-runners/windows-owned-process.cs",
        ["GitProcess.cs"] = "skills/git-worktree-merge/scripts/GitProcess.cs",
        ["restore-missing-shared-assets.cs"] = "skills/dotnet-new-app-slnx/scripts/restore-missing-shared-assets.cs",
        ["CommandArguments.cs"] = "skills/dotnet-nuget-update/scripts/CommandArguments.cs",
    };

    /// <summary>Fails with every copy that differs from its canonical source. Returns the number of copies checked.</summary>
    internal static async Task<int> VerifyAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var drifted = new List<string>();
        var copies = 0;
        foreach (var path in await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!Canonical.TryGetValue(path[(path.LastIndexOf('/') + 1)..], out var canonical) || path == canonical)
            {
                continue;
            }

            copies++;
            var expected = await source.ReadTextAsync(canonical, cancellationToken).ConfigureAwait(false);
            var actual = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(expected.ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"), StringComparison.Ordinal))
            {
                drifted.Add($"{path} (canonical: {canonical})");
            }
        }

        return drifted.Count == 0
            ? copies
            : throw new InvalidDataException($"Vendored copies drifted from their canonical source: {string.Join(", ", drifted)}.");
    }
}
