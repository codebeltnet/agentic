namespace Acme.Feed;

public interface IFeedSource
{
    /// <summary>Asks the feed once and returns its HTTP status.</summary>
    Task<int> FetchAsync(CancellationToken token);
}

public sealed class FeedClient
{
    private readonly IFeedSource source;
    private readonly Func<TimeSpan, CancellationToken, Task> wait;

    public FeedClient(IFeedSource source, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.wait = wait ?? Task.Delay;
    }

    public async Task<int> GetAsync(CancellationToken token = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var status = await source.FetchAsync(token);
            if (status is not (429 or >= 500) || attempt >= FeedOptions.MaxAttempts) return status;
            await wait(Backoff.GetDelay(attempt), token);
        }
    }
}
