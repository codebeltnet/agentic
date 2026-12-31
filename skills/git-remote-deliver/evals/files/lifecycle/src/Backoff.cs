namespace Acme.Feed;

public static class Backoff
{
    public static readonly TimeSpan Maximum = TimeSpan.FromSeconds(60);

    /// <summary>The wait after the given attempt, which starts at 1.</summary>
    public static TimeSpan GetDelay(int attempt)
    {
        var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        return delay > Maximum ? Maximum : delay;
    }
}
