# LlmKeyPool — Design

A provider-agnostic **API key pool** for .NET: rotation, quota-aware cooldown, per-key
concurrency limits, health tracking and durable state — for applications that hold
multiple LLM API keys (multiple accounts, multiple tenants, BYOK, multi-region
deployments) and need requests to keep flowing when one key is rate limited.

> **Not a replacement for Polly.** Polly answers *"this request failed — how do I retry it?"*.
> LlmKeyPool answers *"which credential should this request use, and which ones are burnt right now?"*.
> They compose: the pool picks the key, Polly wraps the call.

---

## 1. Problem statement

`429` from an LLM provider is not a generic transient fault. It carries a **dimension**
(requests/minute, tokens/minute, requests/day, tokens/day) and a **recovery window** that
can range from 20 seconds to the next daily reset in the provider's own timezone. Retrying
the same key with exponential backoff is the wrong move: the key is out of budget, not
momentarily unlucky.

What is actually needed:

```
                       ┌──────────────────────────────┐
   request ───────────▶│          IKeyPool            │
                       │                              │
                       │  select ──▶ lease ──▶ report │
                       └───────┬──────────────────────┘
                               │
        ┌──────────┬───────────┼───────────┬──────────┐
        ▼          ▼           ▼           ▼          ▼
     key #1     key #2      key #3      key #4     key #5
    cooling     cooling    available    disabled   available
   RPD · 6h12m  TPM · 18s  in-flight:2    401      in-flight:0
```

### 1.1 Prior art

A scan of nuget.org (2026-08-25, search index `azuresearch-usnc`) found no package occupying
this slot:

| Query | Total hits | Anything that pools LLM keys? |
|---|---|---|
| `key pool` | 22 | No — `AsyncKeyedLock`, Redis extensions, IIS app-pool helpers |
| `api key rotation` | 19 | No — auth kits, vaults, secret encryption |
| `llm key` | 60 | No — client SDKs, prompt-testing harnesses |

The single partial overlap is `AIClient.Providers.GoogleGemini` (v1.0.1, ~900 downloads),
a Gemini-specific client library that lists key rotation among "39 enterprise features".
It is a full client, not a composable primitive, and it is not provider-agnostic.

Everything else in the space is either a **gateway** — a separate process, typically Python
or Go (LiteLLM, Portkey, the various key-proxy projects) — or a **resilience library** that
is deliberately credential-agnostic (Polly, `Microsoft.Extensions.Http.Resilience`). An
in-process, provider-agnostic .NET library for credential selection is genuinely absent.

The package id `LlmKeyPool` and the `LlmKeyPool.*` prefix are both unregistered, so the
sub-package plan in §3 is unobstructed.

---

## 2. Design principles

| Principle | Consequence |
|---|---|
| **Credentials, not transport** | The core never sends an HTTP request. It hands out keys and records verdicts. |
| **Zero mandatory dependencies** | Core targets `net8.0` and `net9.0`, depends only on `Microsoft.Extensions.*.Abstractions`. `netstandard2.0` is deliberately dropped: `TimeProvider` and keyed DI are load-bearing here, and shimming them for a shrinking audience is not worth the cost. |
| **Provider knowledge is a policy, not a fork** | `IKeyFailurePolicy` is swappable; built-ins ship for Gemini / OpenAI / Anthropic / Groq / OpenRouter / Azure OpenAI / Cloudflare. |
| **Secrets never reach a log sink** | Every diagnostic path uses `ApiKey.Id` (a fingerprint), never `ApiKey.Value`. `ToString()` is overridden to mask. |
| **Time is injected** | All cooldown arithmetic goes through `TimeProvider`, so tests use `FakeTimeProvider` — no `Thread.Sleep` in the suite. |
| **State survives restarts** | A day-long quota lock is worthless if it evaporates on redeploy. `IKeyStateStore` persists it. |

---

## 3. Package layout

```
LlmKeyPool                  core: pool, selectors, policies, DI, HttpClient handler
LlmKeyPool.Redis            IKeyStateStore over StackExchange.Redis        (v0.3+)
LlmKeyPool.Diagnostics      health checks + a minimal status endpoint      (v0.4+)
```

Repository:

```
LlmKeyPool.sln
src/LlmKeyPool/
tests/LlmKeyPool.Tests/
samples/LlmKeyPool.Sample.Gemini/       minimal API + curl-able status endpoint
samples/LlmKeyPool.Sample.Worker/       long-running batch (the translate use case)
benchmarks/LlmKeyPool.Benchmarks/       rent/return throughput under contention
docs/                                   DESIGN.md, providers.md, adr/
.github/workflows/ci.yml                build + test on ubuntu/windows
.github/workflows/release.yml           tag -> pack -> push to NuGet.org
```

Repository: `https://github.com/PhucPM89/LlmKeyPool`

---

## 4. Public API

### 4.1 Core model

```csharp
namespace LlmKeyPool;

public sealed class ApiKey : IEquatable<ApiKey>
{
    public ApiKey(string value, string? id = null);

    public string  Value          { get; }        // secret — never logged
    public string  Id             { get; }        // stable fingerprint, safe to log
    public string? Provider       { get; init; }
    public int     Weight         { get; init; } = 1;
    public int?    MaxConcurrency { get; init; }   // overrides the pool default
    public IReadOnlyDictionary<string, string> Tags { get; init; }

    public static string Fingerprint(string value);   // "AIza~4f2c1d9a"
    public override string ToString() => $"ApiKey({Id})";
}

public enum KeyStatus  { Available, Cooling, Disabled }

public enum QuotaClass { None, RequestsPerMinute, TokensPerMinute,
                         RequestsPerDay, TokensPerDay, Concurrency,
                         Auth, Billing, Unknown }

public enum KeyOutcome { Success, RateLimited, QuotaExhausted,
                         Unauthorized, ContentPolicy, Transient, Fatal }

public sealed record KeyState(
    string          KeyId,
    string?         Provider,
    KeyStatus       Status,
    DateTimeOffset? CooldownUntil,
    QuotaClass      LastQuotaClass,
    int             ConsecutiveFailures,
    int             InFlight,
    long            SuccessCount,
    long            FailureCount,
    long            TokensUsed,
    DateTimeOffset? LastUsedAt,
    string?         LastErrorSummary);   // truncated and masked
```

### 4.2 The pool

```csharp
public interface IKeyPool
{
    string Name { get; }

    /// Reserves a key and a concurrency slot. Dispose the lease to release the slot.
    ValueTask<IKeyLease> RentAsync(RentOptions? options = null,
                                   CancellationToken ct = default);

    /// Rent -> run -> classify -> rotate on a key-scoped failure. The common path.
    Task<T> ExecuteAsync<T>(Func<IKeyLease, CancellationToken, Task<T>> action,
                            ExecuteOptions? options = null,
                            CancellationToken ct = default);

    IReadOnlyList<KeyState> Inspect();

    /// Earliest moment any key becomes usable — for schedulers that back off wholesale.
    DateTimeOffset? EarliestAvailableAt { get; }

    KeyPoolSnapshot ExportState();
    void ImportState(KeyPoolSnapshot snapshot);   // cooldowns merge forward, never shorten
    ValueTask SaveStateAsync(CancellationToken ct = default);
}

public interface IKeyLease : IAsyncDisposable
{
    ApiKey Key     { get; }
    int    Attempt { get; }   // 1-based, within one ExecuteAsync call

    void       ReportSuccess(long tokensUsed = 0);
    KeyVerdict ReportFailure(Exception exception);
    KeyVerdict ReportFailure(int statusCode,
                             IReadOnlyDictionary<string, string>? headers = null,
                             string? message = null);
    void       ReportVerdict(KeyVerdict verdict);   // escape hatch for custom classification
}

// Extension, so the core carries no HttpClient dependency of its own:
public static KeyVerdict ReportFailure(this IKeyLease lease,
                                       HttpResponseMessage response,
                                       string? body = null);
```

`RentOptions`:

```csharp
public sealed record RentOptions
{
    public string?   RequireTag  { get; init; }   // "tier=paid", "model=pro", ...
    public string?   AffinityKey { get; init; }   // sticky routing (prompt-cache locality)
    public IReadOnlyCollection<string>? Exclude { get; init; }
    public TimeSpan? MaxWait     { get; init; }   // wait for a cooling key instead of throwing
}
```

When no key is available and `MaxWait` elapses (or is null), `RentAsync` throws
`NoKeyAvailableException` carrying `EarliestAvailableAt` and a per-key summary — so the
caller can park the whole job rather than hot-loop.

### 4.3 Failure classification

This is where the domain value lives.

```csharp
public readonly record struct KeyFailureContext(
    ApiKey               Key,
    HttpResponseMessage? Response,
    Exception?           Exception,
    string?              BodySnippet,
    int                  ConsecutiveFailures,
    DateTimeOffset       Now);

public sealed record KeyVerdict(
    KeyOutcome Outcome,
    TimeSpan   Cooldown,
    QuotaClass QuotaClass,
    string?    Reason)
{
    public static KeyVerdict Success { get; }
    public static KeyVerdict Retryable(string reason);                    // same key; Polly's job
    public static KeyVerdict Rotate(TimeSpan cooldown, QuotaClass q, string reason);
    public static KeyVerdict Disable(string reason);                      // 401/403 — stop using it
}

public interface IKeyFailurePolicy
{
    KeyVerdict Classify(in KeyFailureContext context);
}
```

Resolution order inside the built-in `QuotaAwareFailurePolicy`:

1. **`Retry-After` header** (seconds or HTTP-date) — the provider's own number wins.
2. **Provider rate-limit headers** — `x-ratelimit-reset-requests`, `x-ratelimit-reset-tokens`,
   `anthropic-ratelimit-*-reset`.
3. **Message parsing** — `"Please retry in 58.09s"` (Gemini), `"try again in 3m50.688s"` (Groq),
   `TPD` / `TPM` / `RPD` / `RPM` markers, Cloudflare `"daily free allocation"` / `neurons`.
4. **Quota-class default** — minute-class gets a full minute window plus jitter; day-class
   gets the next reset in the provider's own reset timezone (Gemini resets at **midnight
   America/Los_Angeles** — not UTC, not local).
5. **Unknown class** falls back to a conservative long cooldown. Guessing short here recreates
   a refill-drain loop that hammers a dead key forever. *(Lesson carried over from the
   JavaScript implementation this package is extracted from.)*

Built-in policies:

| Policy | Notes |
|---|---|
| `KeyFailurePolicies.Gemini` | PT daily reset, `generativelanguage` quota messages, `AIza` / `AQ.` key shapes |
| `KeyFailurePolicies.OpenAI` | `x-ratelimit-reset-*`; `insufficient_quota` disables rather than cools |
| `KeyFailurePolicies.AzureOpenAI` | per-deployment 429 plus `Retry-After` |
| `KeyFailurePolicies.Anthropic` | `anthropic-ratelimit-*-reset` (RFC 3339) |
| `KeyFailurePolicies.Groq` | `try again in 3m50.688s`, TPD vs TPM distinction |
| `KeyFailurePolicies.OpenRouter` | credits exhausted disables the key, not a cooldown |
| `KeyFailurePolicies.Cloudflare` | daily neuron allocation reads as a 12-hour lock |
| `KeyFailurePolicies.Generic` | headers plus `Retry-After` only |

`CompositeFailurePolicy` dispatches per key by `ApiKey.Provider`, so one pool can hold
mixed-provider keys.

### 4.4 Selection strategies

```csharp
public interface IKeySelector
{
    IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context);
}
```

A selector returns an *order*, not a single pick: the first choice may be at its concurrency
limit, and the pool needs a fallback without asking again.

| Strategy | Behaviour |
|---|---|
| `RoundRobin` *(default)* | Cursor advanced with `Interlocked.Increment` **at reservation time**, not after the response. Concurrent callers otherwise read the same cursor and stampede the pool in identical order. |
| `LeastLoaded` | Fewest in-flight requests; ties broken by least-recently-used. |
| `LeastRecentlyUsed` | Maximises spacing between hits on one key — best for RPM-bound free tiers. |
| `Weighted` | Honours `ApiKey.Weight`, so paid keys carry more traffic than free ones. |
| `Sticky` | Hash of `RentOptions.AffinityKey` to a key, with fallback. Preserves provider-side prompt caching. |
| `Fallback` | Ordered tiers: exhaust tier 0 before touching tier 1 (paid before free, primary before backup). |

Candidates are always filtered first: `Available` before `Cooling`, `Disabled` never.
When every key is cooling, candidates are ordered by soonest `CooldownUntil`, and the
pool either waits (`MaxWait`) or throws.

### 4.5 Concurrency

Each key owns a `SemaphoreSlim(MaxConcurrency)`. Renting takes a slot; disposing the lease
returns it. A pool-wide `MaxConcurrency` sits on top as a second gate. This prevents the
classic failure where 100 parallel chunks all pick key #1 because none has failed *yet*.

### 4.6 State persistence

```csharp
public interface IKeyStateStore
{
    ValueTask<KeyPoolSnapshot?> LoadAsync(string poolName, CancellationToken ct);
    ValueTask SaveAsync(string poolName, KeyPoolSnapshot snapshot, CancellationToken ct);
}
```

`KeyPoolSnapshot` is versioned (`SchemaVersion`) and keyed by `ApiKey.Id` fingerprints —
**the snapshot never contains key material**, so it is safe to write to a mounted volume,
a blob, or Redis. Implementations: `InMemoryKeyStateStore` (default), `FileKeyStateStore`
(atomic write-and-rename, debounced), and `RedisKeyStateStore` in a separate package, which
lets several processes share one pool's health view.

---

## 5. Integration surfaces

### 5.1 Registration

```csharp
builder.Services.AddLlmKeyPool("gemini", pool =>
{
    pool.AddKeys(builder.Configuration["Gemini:ApiKeys"]!);   // CSV / newline / semicolon
    pool.Provider             = "gemini";
    pool.Selector             = KeySelectors.LeastRecentlyUsed;
    pool.MaxConcurrencyPerKey = 4;
    pool.FailurePolicy        = KeyFailurePolicies.Gemini;
    pool.PersistTo(new FileKeyStateStore("state/gemini-keys.json"));
});
```

Multiple named pools coexist; resolve one with `IKeyPoolProvider.Get("gemini")` or
`[FromKeyedServices("gemini")] IKeyPool pool`.

### 5.2 HttpClient handler — the idiomatic path

```csharp
builder.Services.AddHttpClient("gemini", c => c.BaseAddress = new(".../v1beta/"))
    .AddLlmKeyPool("gemini", o =>
    {
        o.Placement      = KeyPlacement.Header("x-goog-api-key");
        //                 KeyPlacement.BearerToken()
        //                 KeyPlacement.QueryString("key")
        //                 KeyPlacement.Custom((req, key) => ...)
        o.MaxKeyAttempts = 3;
    })
    .AddStandardResilienceHandler();     // Polly, inside each per-key attempt
```

Caller code stays untouched:

```csharp
var response = await http.PostAsJsonAsync(
    "models/gemini-2.5-flash:generateContent", body, ct);
```

The handler rents a key, injects it, sends, classifies the response, marks a cooldown on a
key-scoped failure, and retries with the **next** key up to `MaxKeyAttempts`.

> Constraint: retrying across keys requires a replayable request body. The handler buffers
> content once when `MaxKeyAttempts > 1`; streaming request bodies are rented once, and
> that limitation is documented rather than hidden.

### 5.3 Manual control

```csharp
var result = await pool.ExecuteAsync(async (lease, ct) =>
{
    var res = await client.CallAsync(lease.Key.Value, prompt, ct);
    lease.ReportSuccess(res.Usage.TotalTokens);
    return res;
}, ct: ct);
```

`ExecuteAsync` reports failure automatically from a thrown exception when the delegate did
not report one, so the minimal form is still correct.

### 5.4 Observability

- `Meter("LlmKeyPool")`: `llmkeypool.rent.count`, `llmkeypool.rent.wait` (histogram),
  `llmkeypool.key.cooldown.count{quota_class}`, `llmkeypool.keys.available` (gauge),
  `llmkeypool.key.inflight` (gauge).
- `ActivitySource("LlmKeyPool")`: one span per rent, tagged `llmkeypool.key.id`,
  `llmkeypool.attempt`, `llmkeypool.outcome`.
- `ILogger` at `Debug` for rotation, `Warning` for cooldown, `Error` for pool exhaustion —
  always with `Id`, never `Value`.
- `pool.Inspect()` drives a status view:

```
key         status     quota   resumes in   ok/err   tokens
──────────  ─────────  ──────  ───────────  ───────  ──────
AIzaSyB…f2  cooling    RPD     6h 12m       412/3    1.2M
AIzaSyC…9a  cooling    TPM     18s          388/1    980K
AIzaSyD…7c  available  —       —            401/0    1.1M
AQ.Ab8R…d1  disabled   Auth    —            0/1      0
```

---

## 6. Threading and correctness notes

1. **Cursor reservation is atomic.** `Interlocked.Increment` on the round-robin cursor runs
   when the candidate order is *built*, not when a response arrives.
2. **Cooldown writes are idempotent under races.** `CooldownUntil` only ever moves forward
   (`Math.Max`), so two concurrent 429s on one key cannot shorten the lock.
3. **`ConsecutiveFailures` resets on success**, and escalates only `Unknown`-class failures —
   never a class the provider stated explicitly.
4. **Leases are `IAsyncDisposable` and slot-safe.** A dropped lease (no report) releases the
   concurrency slot and records neither success nor failure.
5. **No `Task.Delay` inside the core** — waiting on a cooling key uses `TimeProvider.CreateTimer`,
   so `FakeTimeProvider` drives it instantly in tests.

---

## 7. Test plan

`tests/LlmKeyPool.Tests`, xUnit plus `Microsoft.Extensions.TimeProvider.Testing`:

- **Selection** — round-robin fairness, LRU spacing, weighted distribution, sticky affinity,
  fallback tiering, exclusion lists.
- **Classification** — a table-driven suite of real 429 payloads and headers per provider
  (`tests/fixtures/*.json`), asserting `(Outcome, QuotaClass, Cooldown)`.
- **Cooldown maths** — Gemini PT daily reset across a DST boundary; `Retry-After` as seconds
  and as an HTTP-date; unknown-class conservatism.
- **Concurrency** — N parallel rents never exceed `MaxConcurrency` per key, and a cold pool
  never stampedes onto key #1 (this asserts the reservation fix).
- **Persistence** — snapshot round-trip, no key material serialised, a day-long cooldown
  surviving a simulated restart, schema upgrade path.
- **HttpClient handler** — rotation across three keys on 429 via a stub `HttpMessageHandler`,
  body replay, `MaxKeyAttempts` respected.

---

## 8. Roadmap

| Version | Contents |
|---|---|
| **v0.1** ✅ | Core pool, round-robin + LRU + least-loaded, `Generic` / `Gemini` / `OpenAI` policies, in-memory store, DI, `HttpResponseMessage` bridge, 97 tests, README |
| **v0.2** | `HttpClient` handler and `KeyPlacement`, `FileKeyStateStore`, metrics and tracing, both samples |
| **v0.3** | Remaining provider policies, weighted / sticky / fallback selectors, `LlmKeyPool.Redis` |
| **v0.4** | Health checks and status endpoint, benchmarks, allocation budget for the rent path |
| **v1.0** | API frozen (`PublicAPI.Shipped.txt`), XML docs complete, docs site, SourceLink, deterministic and signed builds |

---

## 9. Scope boundaries

Deliberately **out of scope**:

- Sending LLM requests, building prompts, or parsing responses — that belongs to the caller's SDK.
- Retry, backoff, or circuit-breaking *within* one key — Polly owns this and composes cleanly.
- Cost accounting and model routing — a different product; the pool exposes token counts and stops there.
- Running as a proxy or gateway process — this is an in-process library.

**Positioning note.** The package targets applications that legitimately hold several
credentials: multi-tenant products where each tenant brings a key, teams with separate
dev / staging / prod projects, multi-region Azure OpenAI deployments, and paid-to-backup
failover chains. Whether a particular set of keys may be pooled is governed by each
provider's terms; the library does not, and cannot, make quota limits disappear.
