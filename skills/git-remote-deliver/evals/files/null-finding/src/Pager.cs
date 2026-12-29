public sealed class Pager
{
    private readonly IReadOnlyList<Item> source;

    public Pager(IReadOnlyList<Item> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
    }

    public int PageSize { get; init; } = 50;

    public int Pages => (source.Count + PageSize - 1) / PageSize;
}
