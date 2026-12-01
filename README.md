# Inventory Aggregation Service

A small ASP.NET Core (.NET 10 LTS) service that retrieves the complete inventory from the Prolog Mobile Inventory API, validates and deduplicates the dataset, and aggregates available stock by category.

## Setup and running

Prerequisites: .NET 10 SDK and Git (or Visual Studio with .NET 10 support). From the repository root:

```powershell
dotnet restore InventoryService.slnx
dotnet build InventoryService.slnx -c Release
dotnet test InventoryService.slnx -c Release
```

Configure the staging connection using .NET User Secrets:

```powershell
dotnet user-secrets set "InventoryApi:BaseUrl" "https://stg.prologmobile.com/" --project src/Inventory.Api
dotnet user-secrets set "InventoryApi:ApiKey" "YOUR-ASSIGNED-API-KEY" --project src/Inventory.Api
```

The client sends the key in the `x-api-key` header. Do not commit the key or place it in shared configuration files. User Secrets are for local development; environment variables (`InventoryApi__BaseUrl` and `InventoryApi__ApiKey`) can be used in other environments.

```powershell
dotnet run --project src/Inventory.Api --no-launch-profile -- --urls http://localhost:5080 --environment Development
```

Alternatively, start `Inventory.Api` in Visual Studio and use the port displayed in the application logs.

## Endpoint

```http
GET /api/inventory/summary
```

```powershell
curl.exe http://localhost:5080/api/inventory/summary
```

The endpoint returns the complete aggregated dataset, not a page of results. Pagination is an upstream retrieval concern. No local `page` or `pageSize` parameters are required. The root URL is not an API endpoint.

Illustrative response (not actual staging data):

```json
{
  "categories": [
    {
      "category": "ELECTRONICS",
      "totalInventoryValue": 1799.88,
      "availableRecordCount": 1,
      "mostRecentlyUpdated": {
        "id": 1001,
        "name": "Thermal Receipt Printer",
        "category": "Electronics",
        "price": 149.99,
        "quantity": 12,
        "lastUpdated": "2026-10-15T12:30:00Z"
      },
      "items": [
        {
          "id": 1001,
          "name": "Thermal Receipt Printer",
          "category": "Electronics",
          "price": 149.99,
          "quantity": 12,
          "lastUpdated": "2026-10-15T12:30:00Z"
        }
      ]
    }
  ]
}
```

## Architecture

```text
GET /api/inventory/summary
    -> InventorySummaryService
        -> IInventoryApiClient / InventoryApiClient
            -> Prolog Mobile API (paginated HTTP requests)
        -> IInventoryAggregator / InventoryAggregator
    <- InventorySummary
```

- `Program.cs`: dependency injection, typed HttpClient registration through IHttpClientFactory, startup configuration validation, endpoint and Problem Details error mapping.
- `InventoryApiClient.cs`: asynchronous HTTP communication, pagination, retry policies, cancellation and dataset integrity checks.
- `InventoryAggregator.cs`: pure in-memory business transformation, independent of HTTP; the summary service coordinates retrieval and aggregation.
- `Models.cs`: typed records, response contracts, configuration options and upstream exception type.
- `InventoryTests.cs`: xUnit tests using scripted HTTP responses and independent aggregation fixtures. No live credentials are needed for unit tests.

The split keeps transport concerns out of business logic and makes both components independently testable. A database, additional service layers and external resilience packages are unnecessary for this scope.

## Pagination and data integrity

The client requests pages sequentially using `GET /api/records?page=N&pageSize=20`. It uses the first accepted page's metadata to determine how many pages to retrieve. It validates page number, page size, total records, total pages and consistency across pages. It also validates required JSON fields, nonblank names/categories, nonnegative price and quantity, and nondefault UTC timestamps.

### Observed anomaly: overlapping pages

During staging testing, page 1 returned 20 records ending with ID 1020, while page 2 returned 21 records beginning with the same ID. Rejecting the raw page length alone would incorrectly reject a recoverable response.

The client tracks accepted records by ID using a dictionary. Identical duplicate records are ignored, including duplicates within a page. Conflicting duplicates are rejected and the page is retried. Each page must contain the expected number of newly discovered unique records. Records are committed only after the entire page passes validation. The final unique count must equal the advertised total before aggregation. IDs need not be sequential; the observed staging total of 157 is not hard-coded.

Zero-quantity records participate in dataset validation before being excluded from aggregation. An incomplete or inconsistent dataset is never returned as a successful partial summary.

## Aggregation decisions

- Exclude records with zero quantity.
- Normalize the category grouping key using `Category.Trim().ToUpperInvariant()`. Staging responses contained whitespace and case variants of category names, which previously produced redundant groups. Assume that capitalization and surrounding whitespace do not distinguish business categories.
- Preserve original record values, including category spelling, in `items` and `mostRecentlyUpdated` for traceability. The normalized category name appears at the group level.
- Calculate total inventory value as the sum of unit price multiplied by quantity using `decimal`, without additional rounding.
- Count available records, not the sum of quantities.
- Select the most recently updated available record; timestamp ties select the lowest ID.
- Sort categories ordinally and items by ID for deterministic results. Omit categories containing only unavailable stock.
- Return full records in both item collections and the latest-record field rather than a reduced projection.

## Resilience and configuration

A single bounded attempt budget per page covers both HTTP and data failures. HTTP 408, 429 and 5xx, transport/stream failures, timeouts and invalid payloads are retried with exponential backoff and jitter. Retry-After is considered within the dataset deadline. Other non-success statuses fail immediately. Redirects are disabled. Caller cancellation propagates and is not retried.

The per-attempt deadline covers HTTP response headers and body reads. An overall dataset deadline bounds retrieval and retry delays. HttpClient's own timeout is disabled to avoid competing timeout policies.

The original repository defaults are shown below; local configuration may override them. Startup validation rejects values outside the allowed ranges with property-specific messages.

| Setting (InventoryApi section) | Default | Allowed range |
| --- | ---: | ---: |
| MaxPages | 1000 | 1–10000 |
| MaxAttempts | 4 | 1–6 |
| RetryDelayMs | 250 | 0–5000 |
| AttemptTimeoutSeconds | 5 | 1–60 |
| DatasetTimeoutSeconds | 60 | 1–300 |

| Failure | Local response |
| --- | --- |
| Exhausted transient HTTP or transport failures | 503 Service Unavailable |
| Attempt timeout after retries or overall retrieval deadline | 504 Gateway Timeout |
| Invalid data after retries, permanent upstream rejection or inconsistent dataset | 502 Bad Gateway |

Expected upstream failures return Problem Details. Unexpected exceptions are handled by ASP.NET Core exception middleware. Logs identify page acceptance, duplicates, retry attempts, validation failures and the final unique record count without intentionally logging the API key.

## Testing and verification

```powershell
dotnet test InventoryService.slnx
```

Unit tests cover aggregation, normalization, preservation of original records, empty datasets, overlapping pages, identical and conflicting duplicates, incomplete pages, transient HTTP failures, transport recovery, bounded retries and cancellation.

Observed local verification during development:

- Visual Studio build succeeded; all 30 unit tests passed (0 failed, 0 skipped; reported run time 540 ms).
- A live staging-backed request to the local summary endpoint returned HTTP 200; all 21 Postman assertions passed, including category normalization, unique returned IDs, positive quantities, category counts, values and latest timestamps.
- The normalized response was approximately 19.83 KB and took 10.56 seconds in that observed run. This is a single measurement, not a performance benchmark.

The Postman checks establish internal consistency of the returned summary, not independent proof of upstream completeness. Check the `Inventory retrieval completed: 157 unique records` log for the observed staging dataset before filtering unavailable stock. Re-run the Release build and tests from a clean clone before submission; the reported successful run was in Visual Studio Debug configuration.

## Assumptions and known limitations

- The dataset is static, as specified by the assignment. The client assumes stable pagination metadata and dense pages after removing identical overlaps. Persistent short pages or conflicting records fail rather than being silently accepted.
- Counts and unique IDs cannot detect every internally consistent omission or substitution without an authoritative manifest. A plausible but incorrect first page may prevent recovery; no whole-dataset restart is implemented.
- Retrieval is sequential and on demand, with all accepted records held in memory. There is no cache, shared circuit breaker, global concurrency limiter or explicit response-byte limit.
- The observed staging latency has not been profiled sufficiently to attribute it to a particular cause. Sequential retrieval was chosen for simplicity and straightforward integrity validation, not maximum throughput.
- With more time, measure per-page latency and retries, add integration tests for deadline and Retry-After behavior, evaluate bounded concurrency and response-size limits, and consider caching only if freshness requirements permit.
