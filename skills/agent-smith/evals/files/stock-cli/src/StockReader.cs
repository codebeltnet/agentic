using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Stock;

internal sealed record StockItem(string Sku, int Quantity);

internal sealed class StockReader(ILogger<StockReader> logger)
{
    public IReadOnlyList<StockItem> Read()
    {
        var path = Environment.GetEnvironmentVariable("STOCK_FILE") ?? "stock.csv";
        if (!File.Exists(path + ".cache")) logger.LogWarning("No cache for {StockFile}; reading the source file", path);
        return [.. File.ReadLines(path).Skip(1).Select(line => line.Split(',')).Select(fields => new StockItem(fields[0], int.Parse(fields[1], CultureInfo.InvariantCulture)))];
    }
}
