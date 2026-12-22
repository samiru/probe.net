namespace Probe.Sample.Api.Services;

public sealed class OrderDashboardService
{
    private readonly CatalogClient _catalog;
    private readonly PricingService _pricing;

    public OrderDashboardService(CatalogClient catalog, PricingService pricing)
    {
        _catalog = catalog;
        _pricing = pricing;
    }

    public async Task<DashboardSummary> LoadDashboardAsync(int customerId)
    {
        // Deliberate Bottleneck 1: Independent async calls awaited sequentially instead of Task.WhenAll
        var profile = await _catalog.FetchCustomerProfileAsync(customerId).ConfigureAwait(false);
        var orders = await _catalog.FetchRecentOrdersAsync(customerId).ConfigureAwait(false);
        var recommendations = await _catalog.FetchRecommendationsAsync(customerId).ConfigureAwait(false);

        // Deliberate Bottleneck 2: Repeated redundant service calls with cache misses
        decimal discount = 0m;
        for (var i = 0; i < 4; i++)
        {
            discount = await _pricing.GetCustomerDiscountAsync(customerId, i).ConfigureAwait(false);
        }

        // Parallel branch with unexplained parent work (tests interval-union exclusive time)
        var parallelScore = await LoadEnrichedMetricsParallelAsync(customerId).ConfigureAwait(false);

        // Deliberate Bottleneck 3: Expensive repeated LINQ enumeration over lazy sequence
        var lazyFiltered = orders.Where(o => o.Quantity > 0);
        var analyticsChecksum = _pricing.ComputeOrderAnalytics(lazyFiltered);

        // Exercise exception path
        var auditFailed = false;
        try
        {
            await FetchFailingAuditAsync(customerId).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            auditFailed = true;
        }

        // Exercise cancellation path
        var canceled = false;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await RunCancelableCheckAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }

        var revenue = orders.Sum(o => o.Quantity * o.UnitPrice);
        return new DashboardSummary(
            customerId,
            profile.Name,
            orders.Count,
            revenue,
            discount,
            recommendations.Count,
            parallelScore,
            analyticsChecksum,
            auditFailed,
            canceled);
    }

    public async Task<int> LoadEnrichedMetricsParallelAsync(int customerId)
    {
        // Two overlapping ~50ms parallel operations
        var branchA = _catalog.FetchMetricBranchAAsync(customerId);
        var branchB = _catalog.FetchMetricBranchBAsync(customerId);
        var results = await Task.WhenAll(branchA, branchB).ConfigureAwait(false);

        // Unexplained parent elapsed time not covered by any instrumented child
        await Task.Delay(35).ConfigureAwait(false);
        return results[0] + results[1];
    }

    public async Task FetchFailingAuditAsync(int customerId)
    {
        await Task.Delay(10).ConfigureAwait(false);
        throw new InvalidOperationException($"Simulated audit failure for {customerId}");
    }

    public async Task RunCancelableCheckAsync(CancellationToken ct)
    {
        await Task.Delay(250, ct).ConfigureAwait(false);
    }
}
