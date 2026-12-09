# LlmKeyPool

[![CI](https://github.com/PhucPM89/LlmKeyPool/actions/workflows/ci.yml/badge.svg)](https://github.com/PhucPM89/LlmKeyPool/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/LlmKeyPool.svg)](https://www.nuget.org/packages/LlmKeyPool)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

In-process **LLM capacity, credential, and multi-region deployment control plane** for .NET 8 and 9.

When a .NET service runs across multiple Azure OpenAI regions, Provisioned Throughput (PTU) + Pay-As-You-Go spillover deployments, per-tenant keys, or multi-project API quotas, something has to decide **which credential/endpoint handles each request**, **how to protect prompt-cache locality**, and **when a budget actually resets**. This is that piece — zero sidecar proxy, Native AOT compatible, composable with Polly and `Microsoft.Extensions.AI`.

## Packages

| Package | What it does |
|---|---|
| **`LlmKeyPool`** | Core quota-aware pool, proactive `200 OK` rate-limit steering, per-model scopes, shared `QuotaGroup`, priority spillover, client-side `KeyBudget`, Bounded-Load Rendezvous Hashing, adaptive TTFT P2C, streaming-safe `HttpClient` handler, file persistence, OpenTelemetry. |
| **`LlmKeyPool.Extensions.AI`** | First-class `Microsoft.Extensions.AI` integration (`IChatClient` & `IEmbeddingGenerator`): cached per-credential clients, pre-commit streaming rotation, true TTFT tracking, automatic `UsageDetails` token accounting, automatic prompt-cache affinity, passive `RateLimitTelemetryHandler`. |
| **`LlmKeyPool.Redis`** | Hybrid local-first CRDT cluster coordinator: `<1 µs` local `RentAsync()`, atomic Redis Lua Max-Register / LWW merges, Pub/Sub fanout, periodic anti-entropy reconciliation, fail-open resilience. |

```bash
dotnet add package LlmKeyPool
dotnet add package LlmKeyPool.Extensions.AI   # optional: Microsoft.Extensions.AI (IChatClient)
dotnet add package LlmKeyPool.Redis           # optional: multi-node Kubernetes / Redis CRDT sync
```

## Why retrying on the same credential fails

```
retry-only:   endpoint A → 429 RPD → 1s → 429 → 2s → 429 → give up
key pool:     endpoint A → 429 RPD (model: gpt-4o) → cool (A, gpt-4o) until reset → endpoint B → 200
```

Polly answers *"this call failed — how should I retry it?"*. `LlmKeyPool` answers *"which credential/region should carry this call right now, how much headroom does it have left, and how do we preserve KV/prompt cache?"*. The two compose cleanly.

## Usage with `Microsoft.Extensions.AI` (`IChatClient`)

```csharp
builder.Services.AddLlmKeyPool("openai-prod", pool =>
{
    pool.Provider = "openai";
    pool.FailurePolicy = KeyFailurePolicies.OpenAI;
    pool.Selector = KeySelectors.BoundedAffinity();   // keeps prompt caches warm, spills bursts cleanly
    pool.MaxConcurrencyPerKey = 16;
    pool.DefaultMaxSlotWait = TimeSpan.FromSeconds(2);

    // Primary PTU deployment (Priority 0) with automatic spillover to backup region (Priority 1)
    pool.AddKey(new ApiKey(config["Azure:EastUsKey"]!)
    {
        Endpoint = new Uri("https://eastus.openai.azure.com/openai/deployments/gpt4o/"),
        Priority = 0,
    });
    pool.AddKey(new ApiKey(config["Azure:SwedenKey"]!)
    {
        Endpoint = new Uri("https://swedencentral.openai.azure.com/openai/deployments/gpt4o/"),
        Priority = 1,
    });
});

builder.Services
    .AddPooledChatClient("openai-prod", (_, key) => CreateSdkChatClient(key))
    .UseFunctionInvocation()
    .UseOpenTelemetry();
```

`PooledChatClient` automatically:
- Uses `ChatOptions.ModelId` as the per-model `Scope` (so exhausting `gpt-4o` leaves `gpt-4o-mini` usable on the same credential).
- Derives `AffinityKey` from `ChatOptions.ConversationId` or a stable hash of `ChatOptions.Instructions` / system messages + tool schemas so multi-turn agents hit warm prompt caches.
- Rotates on `429` / `5xx` **before the first streaming token arrives**, records true **TTFT** on the first content chunk, holds the concurrency lease until the `IAsyncEnumerable<ChatResponseUpdate>` finishes, and reports `UsageDetails` token counts back to the pool.

## Usage with `HttpClient`

```csharp
builder.Services.AddLlmKeyPool("gemini", pool =>
{
    pool.Provider = "gemini";
    pool.AddKeys(builder.Configuration["Gemini:ApiKeys"]!);
    pool.FailurePolicy = KeyFailurePolicies.Gemini;
    pool.Selector = KeySelectors.Adaptive;
    pool.MaxConcurrencyPerKey = 4;
    pool.DefaultKeyBudget = new KeyBudget { RequestsPerMinute = 15, TokensPerDay = 1_000_000 };
});

builder.Services.AddHttpClient("gemini", c => c.BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/"))
    .AddLlmKeyPool("gemini", o =>
    {
        o.Placement = KeyPlacement.Header("x-goog-api-key");   // or BearerToken(), QueryString("key")
        o.MaxKeyAttempts = 3;
    })
    .AddStandardResilienceHandler();
```

`KeyPoolHandler` reads proactive rate-limit headers (`x-ratelimit-*`, `anthropic-ratelimit-*`) on **`200 OK`** responses, supports per-key `Endpoint` rewriting for multi-region deployments, caps request-body replay buffering (`MaxBufferedRequestBodyBytes`), and keeps concurrency slots reserved until SSE streaming responses reach EOF or are disposed.

## Quota Intelligence

Built-in profiles ship for **`Generic`**, **`Gemini`**, **`OpenAI`**, **`Anthropic`**, and **`Groq`** (or combine them in one pool with `CompositeFailurePolicy`):

- **Proactive `200 OK` steering:** Tracks `RequestsRemaining`, `TokensRemaining`, and Anthropic's separate `InputTokensRemaining` / `OutputTokensRemaining` with automatic window expiration. When any remaining count hits `0`, the key proactively soft-cools until reset before the next caller hits a `429`.
- **Per-minute vs. Per-day vs. Unknown:** Minute hints (`Retry-After`, reset headers, embedded text) are trusted precisely; day-class limits wait for the provider's real reset clock (e.g., midnight `America/Los_Angeles` with DST handling for Gemini); unnamed `429`s escalate conservatively.
- **Per-model `Scope` & shared `QuotaGroup`:** Cool down `(key, model)` independently, or link keys under the same GCP Project / OpenAI Org (`QuotaGroup`) so sibling keys do not repeatedly hit the same exhausted project quota.
- **Billing, spend limits & overload:** `401`, `402`, `insufficient_quota`, and Anthropic's `enforced_spend_limit_reached` disable the credential; `529 overloaded_error` applies a short backoff; `400`/`404` fail fast without burning the pool.
- **Half-open recovery & jitter:** Keys leaving long cooldowns admit a single probe request before unlocking full concurrency, with jittered wake-ups to prevent thundering herds.

## Selection Strategies

| Selector | Best for |
|---|---|
| `KeySelectors.RoundRobin` | Even spread across homogeneous keys (default). |
| `KeySelectors.WeightedRoundRobin` | Proportional traffic according to `ApiKey.Weight`. |
| `KeySelectors.LeastRecentlyUsed` | Spacing out requests on RPM-limited credentials. |
| `KeySelectors.LeastLoaded` | Balancing active in-flight concurrency. |
| `KeySelectors.MostHeadroom` | Steering toward credentials with the highest remaining rate-limit headroom. |
| `KeySelectors.Affinity` | Pure Rendezvous Hashing (HRW) for maximum prompt-cache stickiness. |
| `KeySelectors.BoundedAffinity(1.25)` | Bounded-Load HRW: preserves prompt caches while spilling hot-tenant bursts onto the next HRW candidate. |
| `KeySelectors.Adaptive` | Power-of-Two-Choices combining `InFlight`, decayed EWMA TTFT latency, and live rate-limit headroom. |

## Multi-Node Cluster Sync (`LlmKeyPool.Redis`) & Durability

- **Single-process restarts:** `pool.PersistTo(new FileKeyStateStore("state/keys.json"))` writes secret-free fingerprint snapshots atomically (including scoped cooldowns) via coalesced single-flight writes.
- **Multi-pod clusters:** `pool.CoordinateWith(new RedisKeyPoolCoordinator(redis))` keeps `RentAsync()` 100% local in-memory while replicating cooldowns (Max-Register CRDT) and disables/reinstates (LWW-Register) across pods via an atomic Redis Lua script, Pub/Sub invalidation, and periodic anti-entropy sync — failing open if Redis is unavailable.
- **Hot-reload & operations:** Call `pool.UpdateKeys(freshKeys)` to add/remove/update credentials without restart; call `pool.Disable(keyId)` / `pool.Reinstate(keyId)` directly on `IKeyPool`; expose `pool.Inspect()` safely (fingerprints only, never secrets).

## Performance (BenchmarkDotNet, .NET 9 X64 RyuJIT)

Measured with `benchmarks/LlmKeyPool.Benchmarks` (full `RentAsync` + `DisposeAsync` round-trip):

| Strategy | 5 keys (Mean / Alloc) | 50 keys (Mean / Alloc) |
|---|---|---|
| `KeySelectors.RoundRobin` | **324 ns** / 194 B | **523 ns** / 199 B |
| `KeySelectors.LeastLoaded` | **382 ns** / 376 B | **2.88 µs** / 1,816 B |
| `KeySelectors.BoundedAffinity()` | **557 ns** / 376 B | **3.44 µs** / 1,816 B |
| `KeySelectors.Adaptive` (P2C + EWMA) | **650 ns** / 440 B | **3.28 µs** / 2,240 B |

## Observability & Testing

Emits OpenTelemetry metrics and traces under `KeyPoolTelemetry.Name` (`"LlmKeyPool"`), keeping all metric tags strictly low-cardinality (`pool`, `quota_class`, `reason`) and placing `llmkeypool.key.id` on trace spans.

Every clock calculation goes through `TimeProvider`, so **182 deterministic tests** (plus Testcontainers Redis 7 Lua integration tests on Linux CI) covering 24-hour windows, DST transitions, CRDT convergence, streaming leases, and concurrent bursts run in under half a second on both `.NET 8` and `.NET 9`.

## Samples

Three runnable offline samples in [samples/](samples/):
- **MEAI** (`LlmKeyPool.Sample.MEAI`) — `Microsoft.Extensions.AI` (`IChatClient`) with multi-region Azure OpenAI PTU + PAYG spillover, `BoundedAffinity` prompt-cache routing, streaming failover, and per-model scope isolation.
- **Worker** (`LlmKeyPool.Sample.Worker`) — batch pipeline demonstrating rotation, revoked-key disabling, and `EarliestAvailableAt` scheduling.
- **API** (`LlmKeyPool.Sample.Api`) — minimal API exposing `GET /keypool`, `POST /keypool/{keyId}/reinstate`, and `503` + `Retry-After` backpressure.

## On Quotas

Always respect your provider's Terms of Service. Pooling is intended for legitimate multi-region deployments, multi-tenant isolation, PTU + PAYG spillover, and multi-project enterprise quotas.

## License

MIT
