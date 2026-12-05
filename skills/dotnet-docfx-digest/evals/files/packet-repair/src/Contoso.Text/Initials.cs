using System;
using System.Linq;

namespace Contoso.Text;

/// <summary>Shortens names.</summary>
public static class Initials
{
    /// <summary>Returns the upper-case first letter of every part of the name.</summary>
    public static string Of(string name) =>
        string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0])));
}
