using Acme.Feed;

var failures = 0;
await Run("a temporary failure is retried", async () =>
{
    var feed = new ScriptedFeed(503, 200);
    Equal(200, await new FeedClient(feed, (_, _) => Task.CompletedTask).GetAsync());
    Equal(2, feed.Calls);
});
await Run("the wait doubles", () =>
{
    Equal(TimeSpan.FromSeconds(2), Backoff.GetDelay(1));
    Equal(TimeSpan.FromSeconds(8), Backoff.GetDelay(3));
    return Task.CompletedTask;
});
await Run("a missing source is rejected", () =>
{
    try
    {
        _ = new FeedClient(null!);
    }
    catch (ArgumentNullException)
    {
        return Task.CompletedTask;
    }

    throw new InvalidOperationException("no exception");
});
await Run("a large attempt waits the maximum", () =>
{
    Equal(Backoff.Maximum, Backoff.GetDelay(100));
    return Task.CompletedTask;
});
await Run("a permanent failure is returned at once", async () =>
{
    var feed = new ScriptedFeed(404);
    Equal(404, await new FeedClient(feed, (_, _) => Task.CompletedTask).GetAsync());
    Equal(1, feed.Calls);
});
await Run("a feed that never recovers is asked five times and waits the worst case", async () =>
{
    var feed = new ScriptedFeed(503);
    var total = TimeSpan.Zero;
    await new FeedClient(feed, (delay, _) => { total += delay; return Task.CompletedTask; }).GetAsync();
    Equal(FeedOptions.MaxAttempts, feed.Calls);
    Equal(FeedOptions.WorstCaseWait, total);
});
await Run("cancelling the call reaches the wait", async () =>
{
    using var stop = new CancellationTokenSource();
    var seen = CancellationToken.None;
    await new FeedClient(new ScriptedFeed(503, 200), (_, token) => { seen = token; return Task.CompletedTask; }).GetAsync(stop.Token);
    Equal(stop.Token, seen);
});
Console.WriteLine(failures == 0 ? "All tests passed." : $"{failures} tests failed.");
return failures == 0 ? 0 : 1;

async Task Run(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"ok   {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception.Message}");
    }
}

static void Equal<T>(T expected, T actual)
{
    if (!Equals(expected, actual)) throw new InvalidOperationException($"expected {expected}, got {actual}");
}

/// <summary>Returns the given statuses in order and repeats the last one.</summary>
internal sealed class ScriptedFeed(params int[] statuses) : IFeedSource
{
    public int Calls { get; private set; }

    public Task<int> FetchAsync(CancellationToken token) => Task.FromResult(statuses[Math.Min(Calls++, statuses.Length - 1)]);
}
