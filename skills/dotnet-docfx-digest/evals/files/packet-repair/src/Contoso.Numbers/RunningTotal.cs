namespace Contoso.Numbers;

/// <summary>Adds amounts one at a time.</summary>
public sealed class RunningTotal
{
    /// <summary>Gets the sum of all amounts added so far.</summary>
    public decimal Current { get; private set; }

    /// <summary>Adds an amount to the total.</summary>
    public void Add(decimal amount) => Current += amount;
}
