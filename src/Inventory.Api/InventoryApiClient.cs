using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
namespace Inventory;
public interface IInventoryApiClient
{
    Task<IReadOnlyList<InventoryRecord>> GetAllAsync(CancellationToken cancellationToken);
}
public sealed class InventoryApiClient(HttpClient http, IOptions<InventoryOptions> options, ILogger<InventoryApiClient> logger) : IInventoryApiClient
{
    private readonly InventoryOptions settings = options.Value;
    private const int Size = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true };

    public async Task<IReadOnlyList<InventoryRecord>> GetAllAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.DatasetTimeoutSeconds));
        try
        {
            var records = new List<InventoryRecord>();
            var ids = new Dictionary<int, InventoryRecord>();
            InventoryPage? first = null;
            for (int page = 1; ; page++)
            {
                var result = await ReadPageAsync(page, first, ids, deadline.Token);
                first ??= result;
                foreach (var item in result.Records) { if (ids.TryAdd(item.Id, item)) records.Add(item); }
                if (page >= first.TotalPages) break;
            }
            if (records.Count != first!.TotalRecords)
                throw new UpstreamException(502, "Inventory record count mismatch.");
            logger.LogInformation("Inventory retrieval completed: {Count} unique records", records.Count);
            return records;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { logger.LogWarning("Inventory dataset deadline exceeded"); throw new UpstreamException(504, "Inventory retrieval deadline exceeded."); }
    }

    private async Task<InventoryPage> ReadPageAsync(int page, InventoryPage? first, Dictionary<int, InventoryRecord> ids, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            UpstreamException failure;
            TimeSpan? retryAfter = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds));
            try
            {
                using var response = await http.GetAsync($"api/records?page={page}&pageSize={Size}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    int status = (int)response.StatusCode;
                    if (status != 408 && status != 429 && status is not (>= 500 and <= 599))
                        throw new UpstreamException(502, $"Upstream rejected request ({status}).");
                    failure = new UpstreamException(503, $"Upstream unavailable ({status}).");
                    retryAfter = response.Headers.RetryAfter?.Delta;
                    if (response.Headers.RetryAfter?.Date is { } date) retryAfter = date - DateTimeOffset.UtcNow;
                }
                else
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    var result = await JsonSerializer.DeserializeAsync<InventoryPage>(stream, Json, timeout.Token);
                    if (result is not null && IsValid(result, page, first, ids)) return result;
                    failure = new UpstreamException(502, "Invalid inventory page or inconsistent dataset.");
                }
            }
            catch (JsonException) { failure = new UpstreamException(502, "Invalid inventory JSON."); }
            catch (HttpRequestException) { failure = new UpstreamException(503, "Inventory transport failure."); }
            catch (IOException) { failure = new UpstreamException(503, "Inventory response stream failure."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Inventory page {Page} attempt {Attempt} canceled; attempt timeout requested: {TimedOut}", page, attempt, timeout.IsCancellationRequested);
                failure = new UpstreamException(504, "Inventory page timed out.");
            }
            if (attempt >= settings.MaxAttempts) throw failure;
            logger.LogWarning("Inventory page {Page} attempt {Attempt} failed; retrying ({Status})", page, attempt, failure.Status);
            var delay = TimeSpan.FromMilliseconds(settings.RetryDelayMs * Math.Pow(2, attempt - 1) * (1 + Random.Shared.NextDouble() * .25));
            if (retryAfter > delay) delay = retryAfter.Value;
            // A server-requested delay longer than the entire budget cannot be honored.
            if (delay > TimeSpan.FromSeconds(settings.DatasetTimeoutSeconds)) throw failure;
            await Task.Delay(delay, ct);
        }
    }

    private bool IsValid(InventoryPage p, int page, InventoryPage? first, Dictionary<int, InventoryRecord> ids)
    {
        bool Invalid(string reason)
        {
            logger.LogWarning("Inventory page {Page} rejected: {Reason}", page, reason);
            return false;
        }

        if (p.Page != page || p.PageSize != Size || p.TotalRecords < 0 || p.Records is null)
            return Invalid("Invalid page metadata or missing records");
        long expectedPages = (p.TotalRecords + (long)Size - 1) / Size;
        if (p.TotalRecords == 0 ? p.TotalPages is not (0 or 1) : p.TotalPages != expectedPages)
            return Invalid("Inconsistent total pages");
        if (p.TotalPages > settings.MaxPages || page > Math.Max(1, p.TotalPages))
            return Invalid("Page outside permitted range");
        if (first is not null && (p.TotalPages != first.TotalPages || p.TotalRecords != first.TotalRecords))
            return Invalid("Dataset metadata changed");

        long expectedCount = Math.Min(Size, p.TotalRecords - (long)(page - 1) * Size);
        var local = new Dictionary<int, InventoryRecord>();
        foreach (var r in p.Records)
        {
            if (r is null || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Category)
                || r.Price < 0 || r.Quantity < 0 || r.LastUpdated == default || r.LastUpdated.Offset != TimeSpan.Zero)
                return Invalid("Invalid record properties");

            if (ids.TryGetValue(r.Id, out var existing) || local.TryGetValue(r.Id, out existing))
            {
                // Record value equality compares all fields; timestamps have already been validated as UTC.
                if (existing != r) return Invalid($"Conflicting duplicate ID {r.Id}");
                continue;
            }
            local.Add(r.Id, r);
        }
        if (local.Count != expectedCount)
            return Invalid($"Expected {expectedCount} new records, received {local.Count} from {p.Records.Length} raw records");

        int duplicates = p.Records.Length - local.Count;
        if (duplicates > 0)
            logger.LogWarning("Inventory page {Page}: ignored {Duplicates} identical duplicate records", page, duplicates);
        logger.LogInformation("Inventory page {Page} accepted: {Raw} raw, {Unique} new records", page, p.Records.Length, local.Count);
        return true;
    }
}
