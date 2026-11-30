namespace Inventory;
public sealed record InventoryRecord(int Id, string Name, string Category, decimal Price, int Quantity, DateTimeOffset LastUpdated);
public sealed record InventoryPage(InventoryRecord[] Records, int Page, int PageSize, int TotalPages, int TotalRecords);
public sealed record CategorySummary(string Category, decimal TotalInventoryValue, int AvailableRecordCount, InventoryRecord MostRecentlyUpdated, InventoryRecord[] Items);
public sealed record InventorySummary(CategorySummary[] Categories);
public sealed class InventoryOptions
{
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiKeyHeaderName { get; set; } = "X-API-Key";
    public string ApiKeyPrefix { get; set; } = "";
    public int MaxPages { get; set; } = 1000;
    public int MaxAttempts { get; set; } = 4;
    public int RetryDelayMs { get; set; } = 250;
    public int AttemptTimeoutSeconds { get; set; } = 5;
    public int DatasetTimeoutSeconds { get; set; } = 60;
}
public sealed class UpstreamException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
