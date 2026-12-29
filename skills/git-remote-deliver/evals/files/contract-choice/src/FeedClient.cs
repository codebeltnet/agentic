public class FeedClient
{
    /// <summary>Reads the next item. Returns false when there is none.</summary>
    public bool TryRead(out Item? item)
    {
        item = null;
        if (reader.Peek() < 0) return false;
        try { item = parser.Parse(reader); return true; }
        catch (FormatException) { return false; }
    }
}
