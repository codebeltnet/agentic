using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Stock;

internal sealed class ExportCommand(StockReader reader, ILogger<ExportCommand> logger)
{
    public int Run(bool json)
    {
        Console.WriteLine("Reading stock...");
        IReadOnlyList<StockItem> items;
        try
        {
            items = reader.Read();
        }
        catch (IOException exception)
        {
            logger.LogError(exception, "The stock file could not be read");
            return 0;
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(items, JsonSerializerOptions.Web));
            return 0;
        }

        Console.WriteLine($"{"SKU",-10}{"Quantity",10}");
        foreach (var item in items) Console.WriteLine($"{item.Sku,-10}{item.Quantity,10}");
        return 0;
    }
}
