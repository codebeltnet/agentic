using System;

namespace Contoso.Numbers;

/// <summary>Expresses one amount as a share of another.</summary>
public static class Percent
{
    /// <summary>Returns the share in percent, rounded to one decimal.</summary>
    public static decimal Of(decimal part, decimal total) => Math.Round(part / total * 100m, 1);
}
