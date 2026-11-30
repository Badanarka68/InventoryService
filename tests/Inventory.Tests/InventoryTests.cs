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
    private static InventoryPage Page(int page, int total, params InventoryRecord[] items) => new(items, page, 25, (total + 24) / 25, total);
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
        var handler = new Handler((n,r) => n switch { 1 => Ok(Page(1,26,Enumerable.Range(1,25).Select(i=>Item(i)).ToArray())), 2 => Ok(Page(2,26,Item(1))), _ => Ok(Page(2,26,Item(26))) });
        using var http = Http(handler); var result = await Client(http).GetAllAsync(default);
        Assert.Equal(26,result.Count); Assert.Equal(3,handler.Calls);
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
}
