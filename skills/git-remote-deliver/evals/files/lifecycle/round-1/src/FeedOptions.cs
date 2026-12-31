namespace Acme.Feed;

public static class FeedOptions
{
    public const int MaxAttempts = 5;

    /// <summary>The sum of the waits of a call that never succeeds.</summary>
    public static TimeSpan WorstCaseWait => Enumerable.Range(1, MaxAttempts - 1).Aggregate(TimeSpan.Zero, (sum, attempt) => sum + Backoff.GetDelay(attempt));
}
