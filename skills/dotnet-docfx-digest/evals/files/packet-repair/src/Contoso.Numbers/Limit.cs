using System;

namespace Contoso.Numbers;

/// <summary>Keeps values inside a range.</summary>
public static class Limit
{
    /// <summary>Returns the value, or the nearest bound when the value lies outside the range.</summary>
    public static int Between(int value, int minimum, int maximum) => Math.Clamp(value, minimum, maximum);
}
