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
    private const int Size = 25;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true };

    public async Task<IReadOnlyList<InventoryRecord>> GetAllAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.DatasetTimeoutSeconds));
        try
        {
            var records = new List<InventoryRecord>();
            var ids = new HashSet<int>();
            InventoryPage? first = null;
            for (int page = 1; ; page++)
            {
                var result = await ReadPageAsync(page, first, ids, deadline.Token);
                first ??= result;
                foreach (var item in result.Records) { ids.Add(item.Id); records.Add(item); }
                if (page >= first.TotalPages) break;
            }
            if (records.Count != first!.TotalRecords)
                throw new UpstreamException(502, "Inventory record count mismatch.");
            return records;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new UpstreamException(504, "Inventory retrieval deadline exceeded."); }
    }

    private async Task<InventoryPage> ReadPageAsync(int page, InventoryPage? first, HashSet<int> ids, CancellationToken ct)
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
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = new UpstreamException(504, "Inventory page timed out."); }
            if (attempt >= settings.MaxAttempts) throw failure;
            logger.LogWarning("Inventory page {Page} attempt {Attempt} failed; retrying ({Status})", page, attempt, failure.Status);
            var delay = TimeSpan.FromMilliseconds(settings.RetryDelayMs * Math.Pow(2, attempt - 1) * (1 + Random.Shared.NextDouble() * .25));
            if (retryAfter > delay) delay = retryAfter.Value;
            // A server-requested delay longer than the entire budget cannot be honored.
            if (delay > TimeSpan.FromSeconds(settings.DatasetTimeoutSeconds)) throw failure;
            await Task.Delay(delay, ct);
        }
    }

    private bool IsValid(InventoryPage p, int page, InventoryPage? first, HashSet<int> ids)
    {
        if (p.Page != page || p.PageSize != Size || p.TotalRecords < 0 || p.Records is null) return false;
        long expectedPages = (p.TotalRecords + (long)Size - 1) / Size;
        if (p.TotalRecords == 0 ? p.TotalPages is not (0 or 1) : p.TotalPages != expectedPages) return false;
        if (p.TotalPages > settings.MaxPages || page > Math.Max(1, p.TotalPages)) return false;
        if (first is not null && (p.TotalPages != first.TotalPages || p.TotalRecords != first.TotalRecords)) return false;
        long expectedCount = Math.Min(Size, p.TotalRecords - (long)(page - 1) * Size);
        if (p.Records.Length != expectedCount) return false;
        var local = new HashSet<int>();
        return p.Records.All(r => r is not null && !string.IsNullOrWhiteSpace(r.Name) && !string.IsNullOrWhiteSpace(r.Category)
            && r.Price >= 0 && r.Quantity >= 0 && r.LastUpdated != default && r.LastUpdated.Offset == TimeSpan.Zero
            && !ids.Contains(r.Id) && local.Add(r.Id));
    }
}
