namespace Probe.Sample.Blazor.Services;

public sealed record EventHistoryResult(
    int CustomerId,
    int LoadCount,
    int RenderRequests,
    string SourceMode,
    int PayloadLength);

public sealed class EventHistoryClient
{
    private readonly HttpClient _httpClient;
    private readonly string? _apiBaseUrl;

    public EventHistoryClient(HttpClient httpClient, string? apiBaseUrl = null)
    {
        _httpClient = httpClient;
        _apiBaseUrl = apiBaseUrl;
    }

    public async Task<string> FetchDashboardPayloadAsync(int customerId)
    {
        if (!string.IsNullOrWhiteSpace(_apiBaseUrl))
        {
            var url = $"{_apiBaseUrl.TrimEnd('/')}/api/dashboard/{customerId}";
            var payload = await _httpClient.GetStringAsync(url).ConfigureAwait(false);
            return payload;
        }

        await Task.Delay(30).ConfigureAwait(false);
        return $"{{\"customerId\":{customerId},\"mode\":\"simulated\"}}";
    }
}
