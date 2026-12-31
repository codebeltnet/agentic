namespace Acme.Feed;

public static class Backoff
{
    public static readonly TimeSpan Maximum = TimeSpan.FromSeconds(60);

    /// <summary>The wait after the given attempt, which starts at 1.</summary>
    public static TimeSpan GetDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        return TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), Maximum.TotalSeconds));
    }
}
