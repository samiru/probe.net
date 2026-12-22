namespace Probe.Sample.Api.Services;

public sealed record OrderLine(int OrderId, string Sku, int Quantity, decimal UnitPrice);
public sealed record CustomerProfile(int CustomerId, string Name, string Tier);
public sealed record DashboardSummary(
    int CustomerId,
    string CustomerName,
    int OrderCount,
    decimal TotalRevenue,
    decimal AppliedDiscount,
    int RecommendationCount,
    int ParallelMetricScore,
    long AnalyticsChecksum,
    bool AuditFailedAsExpected,
    bool CancellationObserved);

public sealed class CatalogClient
{
    public async Task<CustomerProfile> FetchCustomerProfileAsync(int customerId)
    {
        await Task.Delay(55).ConfigureAwait(false);
        return new CustomerProfile(customerId, $"Customer-{customerId}", "Enterprise");
    }

    public async Task<List<OrderLine>> FetchRecentOrdersAsync(int customerId)
    {
        await Task.Delay(65).ConfigureAwait(false);
        var list = new List<OrderLine>(250);
        for (var i = 1; i <= 250; i++)
        {
            list.Add(new OrderLine(i, $"SKU-{i % 25:D3}", (i % 5) + 1, 10m + (i % 17)));
        }
        return list;
    }

    public async Task<List<string>> FetchRecommendationsAsync(int customerId)
    {
        await Task.Delay(50).ConfigureAwait(false);
        return ["SKU-001", "SKU-007", "SKU-013"];
    }

    public async Task<int> FetchMetricBranchAAsync(int customerId)
    {
        await Task.Delay(50).ConfigureAwait(false);
        return customerId * 3;
    }

    public async Task<int> FetchMetricBranchBAsync(int customerId)
    {
        await Task.Delay(50).ConfigureAwait(false);
        return customerId * 5;
    }
}
