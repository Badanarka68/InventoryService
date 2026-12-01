using Inventory;
using Microsoft.Extensions.Options;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.AddOptions<InventoryOptions>().BindConfiguration("InventoryApi")
    .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment), "Configure InventoryApi:BaseUrl.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey) && !string.IsNullOrWhiteSpace(o.ApiKeyHeaderName), "Configure API authentication.")
    .Validate(o => o.MaxPages is > 0 and <= 10000, "MaxPages must be between 1 and 10000.")
    .Validate(o => o.MaxAttempts is > 0 and <= 6, "MaxAttempts must be between 1 and 6.")
    .Validate(o => o.RetryDelayMs is >= 0 and <= 5000, "RetryDelayMs must be between 0 and 5000.")
    .Validate(o => o.AttemptTimeoutSeconds is > 0 and <= 60, "AttemptTimeoutSeconds must be between 1 and 60.")
    .Validate(o => o.DatasetTimeoutSeconds is > 0 and <= 300, "DatasetTimeoutSeconds must be between 1 and 300.")
    .ValidateOnStart();
builder.Services.AddHttpClient<IInventoryApiClient, InventoryApiClient>((sp, client) =>
{
    var o = sp.GetRequiredService<IOptions<InventoryOptions>>().Value;
    client.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.Add(o.ApiKeyHeaderName, string.IsNullOrEmpty(o.ApiKeyPrefix) ? o.ApiKey : $"{o.ApiKeyPrefix} {o.ApiKey}");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IInventoryAggregator, InventoryAggregator>();
builder.Services.AddScoped<InventorySummaryService>();
var app = builder.Build();
app.UseExceptionHandler();
app.MapGet("/api/inventory/summary", async (InventorySummaryService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.GetAsync(ct)); }
    catch (UpstreamException ex) { return Results.Problem(statusCode: ex.Status, title: "Inventory retrieval failed", detail: ex.Message); }
});
app.Run();
