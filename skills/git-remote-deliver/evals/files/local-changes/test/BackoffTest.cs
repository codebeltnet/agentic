using Widget;
using Xunit;

public class BackoffTest
{
    [Fact]
    public void Next_ShouldStopGrowingAtThirtySeconds() => Assert.Equal(TimeSpan.FromSeconds(30), Backoff.Next(9));
}
