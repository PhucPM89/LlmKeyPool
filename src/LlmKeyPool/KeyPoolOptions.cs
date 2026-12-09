using LlmKeyPool.Coordination;
using LlmKeyPool.Policies;
using LlmKeyPool.Selection;
using LlmKeyPool.Storage;

namespace LlmKeyPool;

/// <summary>
/// Configuration for one named pool.
/// </summary>
public sealed class KeyPoolOptions
{
    private int _maxConcurrencyPerKey = int.MaxValue;
    private int _maxKeyAttempts = 3;

    /// <summary>The keys in the pool.</summary>
    public IList<ApiKey> Keys { get; } = [];

    /// <summary>Default provider stamped onto keys added without one.</summary>
    public string? Provider { get; set; }

    /// <summary>Order in which candidate keys are tried. Defaults to <see cref="KeySelectors.RoundRobin"/>.</summary>
    public IKeySelector Selector { get; set; } = KeySelectors.RoundRobin;

    /// <summary>How failures are classified. Defaults to <see cref="KeyFailurePolicies.Generic"/>.</summary>
    public IKeyFailurePolicy FailurePolicy { get; set; } = KeyFailurePolicies.Generic;

    /// <summary>Where health is persisted. Defaults to <see cref="InMemoryKeyStateStore"/>.</summary>
    public IKeyStateStore StateStore { get; set; } = new InMemoryKeyStateStore();

    /// <summary>
    /// Optional real-time cluster coordinator (such as <c>RedisKeyPoolCoordinator</c>) for sharing
    /// cooldowns and disables across processes via CRDT merging.
    /// </summary>
    public IKeyPoolCoordinator? Coordinator { get; set; }

    /// <summary>
    /// Optional default client-side rate/token budget applied to keys that do not specify
    /// <see cref="ApiKey.Budget"/>.
    /// </summary>
    public KeyBudget? DefaultKeyBudget { get; set; }

    /// <summary>Clock used for every cooldown computation and wait. Injected so tests need no real delays.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Concurrency cap per key. Unlimited by default; individual keys may override it through
    /// <see cref="ApiKey.MaxConcurrency"/>.
    /// </summary>
    public int MaxConcurrencyPerKey
    {
        get => _maxConcurrencyPerKey;
        set => _maxConcurrencyPerKey = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxConcurrencyPerKey must be positive.");
    }

    /// <summary>How many distinct keys one <see cref="IKeyPool.ExecuteAsync"/> call may burn.</summary>
    public int MaxKeyAttempts
    {
        get => _maxKeyAttempts;
        set => _maxKeyAttempts = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxKeyAttempts must be positive.");
    }

    /// <summary>
    /// Default for <see cref="RentOptions.MaxWait"/>. Zero means a rent fails immediately rather
    /// than blocking on a cooldown.
    /// </summary>
    public TimeSpan DefaultMaxWait { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Default for <see cref="RentOptions.MaxSlotWait"/>. <see langword="null"/> waits until a
    /// concurrency slot frees up or the caller cancels. Set to a finite duration (or
    /// <see cref="TimeSpan.Zero"/>) for fail-fast backpressure in web APIs.
    /// </summary>
    public TimeSpan? DefaultMaxSlotWait { get; set; }

    /// <summary>
    /// Minimum cooldown duration that activates half-open probing on recovery. When a key leaves a
    /// cooldown at least this long, only one probe request is admitted until it succeeds. Set to
    /// <see langword="null"/> to disable probing. Defaults to 1 minute.
    /// </summary>
    public TimeSpan? ProbeCooldownThreshold { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Upper bound for random jitter added when waiting out a cooldown, to prevent concurrent
    /// waiters from stampeding the same key at the exact reset boundary. Defaults to 250 ms.
    /// </summary>
    public TimeSpan CooldownJitter { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Whether health is written back to <see cref="StateStore"/> after each recorded outcome.
    /// </summary>
    /// <remarks>
    /// Best effort: the write is fire-and-forget so that recording an outcome never blocks the
    /// caller on I/O. A process that exits immediately after its last request can therefore lose
    /// that final write. Call <see cref="IKeyPool.SaveStateAsync"/> and await it during shutdown
    /// when the last cooldown matters, which for a batch job it usually does.
    /// </remarks>
    public bool AutoSaveState { get; set; }

    /// <summary>Adds one key.</summary>
    public KeyPoolOptions AddKey(string value, string? provider = null, int weight = 1, int? maxConcurrency = null)
    {
        Keys.Add(new ApiKey(value)
        {
            Provider = provider ?? Provider,
            Weight = weight,
            MaxConcurrency = maxConcurrency,
        });

        return this;
    }

    /// <summary>Adds a pre-built key.</summary>
    public KeyPoolOptions AddKey(ApiKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Keys.Add(key);
        return this;
    }

    /// <summary>
    /// Adds every key in a delimited string — the shape configuration and environment variables
    /// deliver. Accepts newlines, commas and semicolons, trims blanks and drops duplicates.
    /// </summary>
    public KeyPoolOptions AddKeys(string? delimitedValues)
    {
        foreach (var value in ApiKeyParser.Parse(delimitedValues))
        {
            AddKey(value);
        }

        return this;
    }

    /// <summary>Adds several keys.</summary>
    public KeyPoolOptions AddKeys(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        foreach (var value in values)
        {
            AddKeys(value);
        }

        return this;
    }

    /// <summary>Persists health to <paramref name="store"/> and enables write-back.</summary>
    public KeyPoolOptions PersistTo(IKeyStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        StateStore = store;
        AutoSaveState = true;
        return this;
    }

    /// <summary>Coordinates real-time health across cluster nodes via <paramref name="coordinator"/>.</summary>
    public KeyPoolOptions CoordinateWith(IKeyPoolCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);

        Coordinator = coordinator;
        return this;
    }
}
