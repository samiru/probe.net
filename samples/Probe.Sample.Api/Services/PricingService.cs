namespace Probe.Sample.Api.Services;

public sealed class PricingService
{
    private readonly Dictionary<string, decimal> _cache = new();

    // Deliberate cache-miss / repeated-call bottleneck: key varies by request nonce so cache misses repeatedly.
    public async Task<decimal> GetCustomerDiscountAsync(int customerId, int callIndex)
    {
        var brokenCacheKey = $"{customerId}-{callIndex}";
        if (_cache.TryGetValue(brokenCacheKey, out var cached))
        {
            return cached;
        }

        await Task.Delay(25).ConfigureAwait(false);
        var discount = 0.05m + (customerId % 3) * 0.02m;
        _cache[brokenCacheKey] = discount;
        return discount;
    }

    // Deliberate CPU-bound + repeated LINQ enumeration bottleneck
    public long ComputeOrderAnalytics(IEnumerable<OrderLine> orders)
    {
        long checksum = 0;
        // Repeatedly enumerates the IEnumerable sequence instead of materializing once
        for (var pass = 0; pass < 40; pass++)
        {
            var count = orders.Count();
            var sum = orders.Sum(o => (long)(o.Quantity * o.UnitPrice));
            var max = orders.Max(o => o.UnitPrice);
            var top = orders.OrderByDescending(o => o.UnitPrice * o.Quantity).Take(5).ToList();
            checksum += count + sum + (long)max + top.Count;
        }

        return checksum;
    }
}
