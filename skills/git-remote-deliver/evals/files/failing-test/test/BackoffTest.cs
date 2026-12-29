using Widget;
using Xunit;

public class BackoffTest
{
    [Theory]
    [InlineData(9)]
    [InlineData(2000)]
    public void Next_ShouldNeverExceedThirtySeconds(int attempt) => Assert.Equal(TimeSpan.FromSeconds(30), Backoff.Next(attempt));
}
