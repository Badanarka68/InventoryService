# Inventory Service

Small ASP.NET Core .NET 10 LTS service that retrieves and validates the complete inventory before aggregating available stock.

## Setup
Install the .NET 10 SDK. From the repository root:

```sh
dotnet restore InventoryService.slnx
dotnet build InventoryService.slnx
dotnet test InventoryService.slnx
dotnet user-secrets set "InventoryApi:BaseUrl" "https://YOUR-HOST/" --project src/Inventory.Api
dotnet user-secrets set "InventoryApi:ApiKey" "YOUR-KEY" --project src/Inventory.Api
dotnet run --project src/Inventory.Api -- --urls http://localhost:5080 --environment Development
```

The base URL should be the service root, before `api/records`. Default authentication is `X-API-Key`. For bearer authentication, set user secrets `InventoryApi:ApiKeyHeaderName` to `Authorization` and `InventoryApi:ApiKeyPrefix` to `Bearer`. Environment variables such as `InventoryApi__ApiKey` work in any environment. Use HTTPS for the real upstream. Never commit credentials.

```sh
curl http://localhost:5080/api/inventory/summary
```

## Architecture
The typed HTTP client is registered through IHttpClientFactory. It owns pagination, transport, retry and integrity checks. The aggregator is a pure synchronous CPU transformation with no HTTP dependency. The application service coordinates these two components; the minimal endpoint maps expected upstream failures to Problem Details. No database or additional architectural layers are necessary. The test project uses a scripted HTTP handler without live credentials.

## Resilience and integrity
Sequential requests use page size 25. Every page must match its requested index and size, mathematically consistent totals, expected item count and unique IDs. Later pages must agree with the first accepted page. Required JSON constructor parameters are enforced; null/blank strings, negative price/quantity and non-UTC or default timestamps are rejected. Zero-stock records participate in validation before filtering. Empty datasets may report zero or one page. Invalid pages are retried without committing their records. Final count must equal the advertised total.

One shared per-page attempt budget (four attempts by default) covers HTTP and data failures, avoiding nested retry multiplication. HTTP 408, 429, 5xx, transport failures, timeouts and invalid payloads are retried with exponential backoff and jitter; Retry-After is respected within the overall budget. Other non-success statuses fail immediately. Redirects are disabled. Five-second attempt deadlines include body reads; a 60-second dataset deadline bounds the entire operation. Caller cancellation propagates. Exhausted transport/status failures map to 503, timeouts to 504, invalid data and permanent upstream errors to 502. No partial success is returned. Unexpected exceptions use framework exception handling.

## Decisions and limitations
- Case-sensitive ordinal category grouping, categories sorted ordinally, items sorted by ID. Timestamp ties choose the lowest ID. Categories containing only zero-stock items are omitted. Monetary arithmetic uses decimal without extra rounding.
- Response includes the full record (including category) in items and mostRecentlyUpdated rather than a reduced projection, to preserve traceability.
- Assumes dense pages, stable ordering and accurate metadata for successful responses. A plausible but false first page can prevent recovery; no whole-dataset restart is implemented. Counts and IDs cannot detect all internally consistent upstream omissions or substitutions without an authoritative manifest.
- On-demand sequential retrieval, all records in memory, bounded page count. No cache, shared circuit breaker, global concurrency limiter or explicit response-byte limit. For production, consider those protections, bounded parallelism after measuring rate limits, and integration tests for deadlines and Retry-After.
- Authentication format and real upstream URL were not supplied. Configuration supports common header formats but live compatibility is unverified.
- Build and tests have not been executed in the generation environment because the .NET SDK is unavailable. Run the commands above before submission. Tests cover core behavior, not every possible failure mode. Git history reflects staged artifact generation, not a verified development session.
