using System.Text.Json;
using Probe.Sample.Blazor.Components.Pages;
using Probe.Sample.Blazor.Services;

if (args.Contains("--run-blazor-scenario", StringComparer.OrdinalIgnoreCase))
{
    string? apiUrl = null;
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals("--api-url", StringComparison.OrdinalIgnoreCase))
        {
            apiUrl = args[i + 1];
            break;
        }
    }

    using var http = new HttpClient();
    var client = new EventHistoryClient(http, apiUrl);
    var page = new EventHistory();
    var mode = string.IsNullOrWhiteSpace(apiUrl) ? "standalone" : "distributed-http";
    var summary = await page.ExecuteLifecycleScenarioAsync(client, 42, mode);
    Console.WriteLine(JsonSerializer.Serialize(summary));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<EventHistoryClient>();

var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Run();
return 0;
