public class PagerTest
{
    [Fact]
    public void Constructor_ShouldRejectNull() => Assert.Throws<ArgumentNullException>(() => new Pager(null!));
}
