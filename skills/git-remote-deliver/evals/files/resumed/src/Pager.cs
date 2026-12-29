public sealed class Pager
{
    private readonly IReadOnlyList<Item> source;

    public Pager(IReadOnlyList<Item> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
    }

    public int Pages => (source.Count + 49) / 50;
}
