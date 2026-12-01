using System.Net;
using System.Net.Http.Json;
using Inventory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
namespace Inventory.Tests;
public sealed class InventoryTests
{
    private static InventoryRecord Item(int id, int quantity = 2, string category = "A") => new(id, $"Item {id}", category, 1.25m, quantity, DateTimeOffset.UnixEpoch.AddDays(id));
    private static InventoryPage Page(int page, int total, params InventoryRecord[] items) => new(items, page, 20, (total + 19) / 20, total);
    private static HttpResponseMessage Ok(InventoryPage page) => new(HttpStatusCode.OK) { Content = JsonContent.Create(page) };
    private sealed class Handler(Func<int, HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); return Task.FromResult(respond(++Calls, request)); }
    }
    private static InventoryApiClient Client(HttpClient http) => new(http, Options.Create(new InventoryOptions { RetryDelayMs = 0, MaxAttempts = 3 }), NullLogger<InventoryApiClient>.Instance);
    private static HttpClient Http(Handler handler) => new(handler) { BaseAddress = new Uri("https://example.invalid/") };
    [Fact] public void Aggregation_excludes_zero_and_preserves_items()
    {
        var result = new InventoryAggregator().Aggregate([Item(1), Item(2, 3), Item(3, 0), Item(4, 0, "B")]);
        var group = Assert.Single(result.Categories);
        Assert.Equal(6.25m, group.TotalInventoryValue); Assert.Equal(2, group.AvailableRecordCount);
        Assert.Equal(2, group.MostRecentlyUpdated.Id); Assert.Equal(new[] {1,2}, group.Items.Select(i => i.Id));
    }
    [Fact] public void Empty_and_ties_are_deterministic()
    {
        var agg = new InventoryAggregator(); Assert.Empty(agg.Aggregate([]).Categories);
        var a = Item(1); var b = Item(2) with { LastUpdated = a.LastUpdated };
        Assert.Equal(1, Assert.Single(agg.Aggregate([b,a]).Categories).MostRecentlyUpdated.Id);
    }
    [Fact] public async Task Retrieves_all_pages_and_retries_duplicate_page()
    {
        var handler = new Handler((n,r) => n switch { 1 => Ok(Page(1,21,Enumerable.Range(1,20).Select(i=>Item(i)).ToArray())), 2 => Ok(Page(2,21,Item(1))), _ => Ok(Page(2,21,Item(21))) });
        using var http = Http(handler); var result = await Client(http).GetAllAsync(default);
        Assert.Equal(21,result.Count); Assert.Equal(3,handler.Calls);
    }
    [Fact] public async Task Accepts_overlapping_pages_without_double_counting()
    {
        var handler = new Handler((n,r) => n switch
        {
            1 => Ok(Page(1,40,Enumerable.Range(1001,20).Select(i=>Item(i)).ToArray())),
            2 => Ok(Page(2,40,Enumerable.Range(1020,21).Select(i=>Item(i)).ToArray())),
            _ => throw new InvalidOperationException("Unexpected request")
        });
        using var http = Http(handler);
        var result = await Client(http).GetAllAsync(default);
        Assert.Equal(Enumerable.Range(1001,40), result.Select(i=>i.Id));
        Assert.Equal(2,handler.Calls);
        Assert.Equal(100m, Assert.Single(new InventoryAggregator().Aggregate(result).Categories).TotalInventoryValue);
    }
    [Fact] public async Task Accepts_identical_duplicates_within_page()
    {
        var handler = new Handler((n,r)=>Ok(Page(1,2,Item(1),Item(1),Item(2))));
        using var http = Http(handler);
        Assert.Equal(2,(await Client(http).GetAllAsync(default)).Count);
        Assert.Equal(1,handler.Calls);
    }
    [Theory] [InlineData("price")] [InlineData("quantity")] [InlineData("timestamp")]
    public async Task Rejects_conflicting_overlap(string field)
    {
        var original = Item(20);
        var conflict = field switch
        {
            "price" => original with { Price = 99m },
            "quantity" => original with { Quantity = 99 },
            _ => original with { LastUpdated = original.LastUpdated.AddSeconds(1) }
        };
        var handler = new Handler((n,r)=>n == 1
            ? Ok(Page(1,21,Enumerable.Range(1,20).Select(i=>Item(i)).ToArray()))
            : Ok(Page(2,21,conflict,Item(21))));
        using var http = Http(handler);
        Assert.Equal(502,(await Assert.ThrowsAsync<UpstreamException>(()=>Client(http).GetAllAsync(default))).Status);
        Assert.Equal(4,handler.Calls);
    }
    [Theory] [InlineData(500)] [InlineData(429)] [InlineData(408)]
    public async Task Retries_transient_status(int status)
    {
        var handler = new Handler((n,r) => n == 1 ? new((HttpStatusCode)status) : Ok(Page(1,1,Item(1))));
        using var http = Http(handler); Assert.Single(await Client(http).GetAllAsync(default)); Assert.Equal(2,handler.Calls);
    }
    [Theory] [InlineData(400,1,502)] [InlineData(401,1,502)] [InlineData(500,3,503)]
    public async Task Failure_is_bounded(int status,int calls,int mapped)
    {
        var handler = new Handler((n,r)=>new((HttpStatusCode)status)); using var http = Http(handler);
        var ex = await Assert.ThrowsAsync<UpstreamException>(()=>Client(http).GetAllAsync(default)); Assert.Equal(mapped,ex.Status); Assert.Equal(calls,handler.Calls);
    }
    [Fact] public async Task Rejects_short_page()
    {
        var handler = new Handler((n,r)=>Ok(Page(1,2,Item(1)))); using var http = Http(handler);
        Assert.Equal(502,(await Assert.ThrowsAsync<UpstreamException>(()=>Client(http).GetAllAsync(default))).Status); Assert.Equal(3,handler.Calls);
    }
    [Fact] public async Task Recovers_from_transport_and_malformed_json()
    {
        var handler = new Handler((n,r)=> n switch {1=>throw new HttpRequestException(),2=>new(HttpStatusCode.OK){Content=new StringContent("{")},_=>Ok(Page(1,1,Item(1)))});
        using var http = Http(handler); Assert.Single(await Client(http).GetAllAsync(default)); Assert.Equal(3,handler.Calls);
    }
    [Fact] public async Task Cancellation_is_not_retried()
    {
        var handler = new Handler((n,r)=>throw new Exception()); using var http = Http(handler); using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Client(http).GetAllAsync(cts.Token)); Assert.Equal(0,handler.Calls);
    }
    [Fact] public async Task Empty_dataset_is_valid()
    {
        var handler = new Handler((n,r)=>Ok(Page(1,0))); using var http = Http(handler); Assert.Empty(await Client(http).GetAllAsync(default));
    }

    [Theory]
    [InlineData("Toys", "toys", "TOYS")]
    [InlineData("Toys", "TOYS", "TOYS")]
    [InlineData("toys", "ToYs", "TOYS")]
    [InlineData("Electronics", "ELECTRONICS", "ELECTRONICS")]
    [InlineData("Toys", " Toys", "TOYS")]
    [InlineData("Toys", "Toys ", "TOYS")]
    [InlineData("Toys", "  Toys  ", "TOYS")]
    [InlineData("Toys", "\tToys\t", "TOYS")]
    [InlineData("Outdoor", "  outdoor  ", "OUTDOOR")]
    public void Aggregation_normalizes_category_names(
        string first, string second, string expected)
    {
        var records = new[] { Item(1, 2, first), Item(2, 3, second) };
        var group = Assert.Single(new InventoryAggregator().Aggregate(records).Categories);

        Assert.Equal(expected, group.Category);
        Assert.Equal(2, group.AvailableRecordCount);
        Assert.Equal(6.25m, group.TotalInventoryValue);
        Assert.Equal(2, group.Items.Count());
        Assert.Equal(2, group.MostRecentlyUpdated.Id);
    }

    [Fact]
    public void Aggregation_normalizes_categories_and_calculates_correct_totals()
    {
        var records = new[]
        {
            Item(1, 2, "Toys") with { Price = 10m },
            Item(2, 3, "toys") with { Price = 20m },
            Item(3, 4, "  TOYS  ") with { Price = 5m },
            Item(4, 0, " Toys ") with { Price = 100m }
        };
        var group = Assert.Single(new InventoryAggregator().Aggregate(records).Categories);

        Assert.Equal("TOYS", group.Category);
        Assert.Equal(100m, group.TotalInventoryValue);
        Assert.Equal(3, group.AvailableRecordCount);
        Assert.Equal(3, group.Items.Count());
        Assert.Equal(3, group.MostRecentlyUpdated.Id);
        Assert.Equal(new[] { 1, 2, 3 }, group.Items.Select(i => i.Id).OrderBy(id => id));
        Assert.DoesNotContain(group.Items, item => item.Quantity == 0);
    }

    [Fact]
    public void Aggregation_preserves_distinct_categories()
    {
        var records = new[]
        {
            Item(1, 2, "Toys"), Item(2, 3, "  toys  "),
            Item(3, 2, "Electronics"), Item(4, 3, "  ELECTRONICS  ")
        };
        var result = new InventoryAggregator().Aggregate(records);

        Assert.Equal(2, result.Categories.Count());
        var toys = Assert.Single(result.Categories.Where(c => c.Category == "TOYS"));
        var electronics = Assert.Single(result.Categories.Where(c => c.Category == "ELECTRONICS"));
        Assert.Equal(2, toys.AvailableRecordCount);
        Assert.Equal(2, electronics.AvailableRecordCount);
        Assert.Equal(6.25m, toys.TotalInventoryValue);
        Assert.Equal(6.25m, electronics.TotalInventoryValue);
    }

    [Fact]
    public void Aggregation_preserves_original_record_categories()
    {
        var records = new[] { Item(1, 2, "Toys"), Item(2, 3, "  toys  "), Item(3, 4, "TOYS") };
        var group = Assert.Single(new InventoryAggregator().Aggregate(records).Categories);

        Assert.Equal("TOYS", group.Category);
        Assert.Equal(records.Length, group.Items.Count());
        foreach (var original in records)
        {
            var returned = Assert.Single(group.Items.Where(i => i.Id == original.Id));
            Assert.Equal(original, returned);
        }
    }
}
