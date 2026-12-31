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
