using System;
using System.Collections.Generic;

namespace Contoso.Schedule;

/// <summary>Calculates the waiting time before each repeated attempt.</summary>
public sealed class RetryPlan
{
    private readonly TimeSpan _first;

    /// <summary>Creates a plan whose waiting time doubles after every attempt.</summary>
    public RetryPlan(TimeSpan first) => _first = first;

    /// <summary>Returns the waiting time before each of the given number of retries.</summary>
    public IReadOnlyList<TimeSpan> Delays(int retries)
    {
        var delays = new List<TimeSpan>();
        for (var i = 0; i < retries; i++)
        {
            delays.Add(_first * Math.Pow(2, i));
        }

        return delays;
    }
}
