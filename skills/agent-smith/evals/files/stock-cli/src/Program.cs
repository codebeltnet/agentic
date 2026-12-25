using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Stock;

if (args is not (["export"] or ["export", "--json"]))
{
    Console.WriteLine("Usage: stock export [--json]");
    return 2;
}

var builder = Host.CreateApplicationBuilder();
builder.Services.AddSingleton<StockReader>();
builder.Services.AddSingleton<ExportCommand>();
using var host = builder.Build();
await host.StartAsync();
var exitCode = host.Services.GetRequiredService<ExportCommand>().Run(json: args.Length == 2);
await host.StopAsync();
return exitCode;
