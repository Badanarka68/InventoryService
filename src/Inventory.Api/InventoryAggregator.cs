namespace Inventory;
public interface IInventoryAggregator { InventorySummary Aggregate(IEnumerable<InventoryRecord> records); }
public sealed class InventoryAggregator : IInventoryAggregator
{
    public InventorySummary Aggregate(IEnumerable<InventoryRecord> records) => new(records
        .Where(r => r.Quantity > 0).GroupBy(r => r.Category.Trim().ToUpperInvariant())
        .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var items = g.OrderBy(r => r.Id).ToArray();
            return new CategorySummary(g.Key, items.Sum(r => r.Price * r.Quantity), items.Length,
                items.OrderByDescending(r => r.LastUpdated).ThenBy(r => r.Id).First(), items);
        }).ToArray());
}
public sealed class InventorySummaryService(IInventoryApiClient client, IInventoryAggregator aggregator)
{
    public async Task<InventorySummary> GetAsync(CancellationToken ct) => aggregator.Aggregate(await client.GetAllAsync(ct));
}
