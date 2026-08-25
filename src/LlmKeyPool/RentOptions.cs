namespace LlmKeyPool;

/// <summary>
/// Per-call overrides for <see cref="IKeyPool.RentAsync"/>.
/// </summary>
public sealed record RentOptions
{
    /// <summary>
    /// Restricts candidates to keys carrying this tag, written as <c>name</c> or <c>name=value</c>.
    /// </summary>
    public string? RequireTag { get; init; }

    /// <summary>Routing hint for affinity-aware selectors.</summary>
    public string? AffinityKey { get; init; }

    /// <summary>Key ids to skip — used by <see cref="IKeyPool.ExecuteAsync"/> to avoid retrying a key that just failed.</summary>
    public IReadOnlyCollection<string>? Exclude { get; init; }

    /// <summary>
    /// How long to wait for a key that is currently cooling.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="KeyPoolOptions.DefaultMaxWait"/>, which is zero. Waiting on a
    /// cooldown is opt-in on purpose: a day-class cooldown would otherwise park the caller for
    /// hours with no indication that anything is wrong. Waiting for a <em>concurrency slot</em> on
    /// an otherwise healthy key is separate and always allowed.
    /// </remarks>
    public TimeSpan? MaxWait { get; init; }
}

/// <summary>
/// Per-call overrides for <see cref="IKeyPool.ExecuteAsync"/>.
/// </summary>
public sealed record ExecuteOptions
{
    /// <summary>How many distinct keys one call may burn before giving up.</summary>
    public int? MaxKeyAttempts { get; init; }

    /// <summary>Rent options applied to every attempt.</summary>
    public RentOptions? Rent { get; init; }
}
