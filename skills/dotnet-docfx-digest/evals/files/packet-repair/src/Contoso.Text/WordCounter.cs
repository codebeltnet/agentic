using System;

namespace Contoso.Text;

/// <summary>Counts words. Repeated spaces do not create extra words.</summary>
public static class WordCounter
{
    /// <summary>Returns the number of words in the text.</summary>
    public static int Count(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
}
