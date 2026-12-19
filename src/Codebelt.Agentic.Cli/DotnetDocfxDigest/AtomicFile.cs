using System.Text;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

/// <summary>
/// Replaces a file atomically: the text goes to a temporary sibling that is renamed over the target, so a reader sees the
/// previous content or the new content, never a partial write, and a failed write leaves no temporary file behind.
/// </summary>
internal static class AtomicFile
{
    /// <param name="path">The file to replace.</param>
    /// <param name="text">The new content, written as UTF-8 without a byte order mark.</param>
    /// <param name="prepare">Runs on the temporary file before it replaces the target, for example to restrict its permissions.</param>
    public static void WriteAllText(string path, string text, Action<string>? prepare = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Path.GetFileName(path) + ".tmp." + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            prepare?.Invoke(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
