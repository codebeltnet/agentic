using System;

namespace Contoso.Text;

/// <summary>Creates address segments from titles.</summary>
public static class Slug
{
    /// <summary>Returns the title in lower case with words joined by hyphens.</summary>
    public static string Create(string title) =>
        string.Join('-', title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
