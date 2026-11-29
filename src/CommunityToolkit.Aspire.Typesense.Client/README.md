# CommunityToolkit.Aspire.Typesense — client integration with zero-infrastructure simulation

Aspire-style [Typesense](https://typesense.org) client integrations for **any .NET application** — with or without Aspire — plus the one thing official Aspire integrations don't have: a **built-in in-memory simulation** of Typesense for unit tests, local development and CI.

## Packages

| Package | Purpose |
|---|---|
| `CommunityToolkit.Aspire.Typesense.Client` | Registers a resilient, health-checked, telemetry-enabled `ITypesenseClient` in DI |
| `CommunityToolkit.Aspire.Typesense.Simulation` | Full in-memory Typesense engine behind the same `ITypesenseClient` interface |

## Quick start

### Real Typesense server

```csharp
// Program.cs — any .NET 8+ app
builder.AddTypesenseClient("typesense");
```

Configuration comes from a connection string:

```json
{
  "ConnectionStrings": {
    "typesense": "Endpoint=https://localhost:8108;Key=xyz"
  }
}
```

or from the `Aspire:Typesense` configuration section.

### Zero-infrastructure simulation (the unique bit)

```csharp
builder.AddTypesenseClient("typesense", options =>
    options.UseSimulation(sim =>
        sim.WithCollection("songs", seedSongs)));
```

The DI container now resolves the **same** `ITypesenseClient` interface to a fully in-memory engine — no server, no containers. Your app code and tests are unchanged.

```csharp
// In unit tests — share one simulated server across a suite
var simulator = new InMemoryTypesenseClient();
builder.AddTypesenseClient("typesense", options => options.UseSimulation(simulator));
```

## What the simulation supports (v1)

- Collections: create, retrieve, list, delete, truncate, alias resolution
- Documents: create, upsert, update (patch), retrieve, delete, bulk import with per-document results, export
- Search: `query_by` substring matching, `filter_by` (`:=`, `:!=`, `:>`, `:>=`, `:<`, `:<=`, lists `[v1,v2]`, ranges `[a..b]`, `&&`, `||`, parentheses), `sort_by`, `facet_by`, pagination (`page`/`per_page`, `limit`/`offset`), `include_fields`/`exclude_fields`
- Multi-search, grouped search, union search
- API keys (in-memory), collection aliases, scoped search keys (HMAC, wire-compatible)
- Health endpoint (`RetrieveHealth`)

**Not yet supported**: synonyms/curation sets are stored but not applied to search results; vector search; typo tolerance ranking fidelity. Ranking is best-effort (document order), not BMH relevance.

## Health checks & resilience

- Health check registered as `typesense` (add `typesense.health` request path to your health endpoint), disabled with `DisableHealthChecks = true`.
- The HTTP client uses `Microsoft.Extensions.Http.Resilience` standard handler (retry, circuit breaker, timeout).
- OpenTelemetry activity source: `CommunityToolkit.Aspire.Typesense` (disable with `DisableTracing = true`).

## Building from source

```bash
dotnet build TypesenseAspire.sln
dotnet test
dotnet pack -c Release
```

> Requires the .NET SDK on PATH. In this workspace a local SDK lives at `.tooling/dotnet` — set `DOTNET_ROOT` to it if `dotnet` is not installed globally.

## Publishing

Push a tag `v*` to trigger the publish workflow, or manually:

```bash
dotnet nuget push src/**/bin/Release/*.nupkg --api-key $NUGET_API_KEY --source https://api.nuget.org/v3/index.json
```

## License

MIT
