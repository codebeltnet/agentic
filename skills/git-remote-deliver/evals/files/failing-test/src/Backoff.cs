namespace Widget;

public static class Backoff
{
    public static TimeSpan Next(int attempt)
    {
        var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        return delay > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay;
    }
}
