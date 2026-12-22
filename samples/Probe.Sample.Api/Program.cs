using System.Text.Json;
using Probe.Sample.Api.Services;

if (args.Contains("--run-scenario", StringComparer.OrdinalIgnoreCase))
{
    var catalog = new CatalogClient();
    var pricing = new PricingService();
    var dashboard = new OrderDashboardService(catalog, pricing);
    var summary = await dashboard.LoadDashboardAsync(42);
    Console.WriteLine(JsonSerializer.Serialize(summary));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<CatalogClient>();
builder.Services.AddSingleton<PricingService>();
builder.Services.AddSingleton<OrderDashboardService>();

var app = builder.Build();
app.MapGet("/api/dashboard/{customerId:int}", async (int customerId, OrderDashboardService service) =>
{
    var result = await service.LoadDashboardAsync(customerId);
    return Results.Ok(result);
});

app.Run();
return 0;
