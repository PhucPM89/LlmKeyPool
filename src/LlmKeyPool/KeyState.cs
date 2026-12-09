namespace LlmKeyPool;

/// <summary>
/// An immutable view of one key's health, as returned by <see cref="IKeyPool.Inspect"/>.
/// Contains no secret material and is safe to serialise into a status endpoint.
/// </summary>
/// <param name="KeyId">The key's log-safe <see cref="ApiKey.Id"/>.</param>
/// <param name="Provider">The key's provider discriminator, if set.</param>
/// <param name="Status">Whether the key can be handed out right now.</param>
/// <param name="CooldownUntil">When the key becomes usable again, if it is cooling.</param>
/// <param name="LastQuotaClass">The budget reported as exhausted by the most recent failure.</param>
/// <param name="ConsecutiveFailures">Failures since the last success. Reset by any success.</param>
/// <param name="InFlight">Requests currently holding a concurrency slot on this key.</param>
/// <param name="SuccessCount">Successful attempts recorded for this key.</param>
/// <param name="FailureCount">Failed attempts recorded for this key.</param>
/// <param name="TokensUsed">Tokens reported through <see cref="IKeyLease.ReportSuccess(long)"/>.</param>
/// <param name="LastUsedAt">When the key was last handed out.</param>
/// <param name="LastErrorSummary">Truncated text of the most recent failure.</param>
public sealed record KeyState(
    string KeyId,
    string? Provider,
    KeyStatus Status,
    DateTimeOffset? CooldownUntil,
    QuotaClass LastQuotaClass,
    int ConsecutiveFailures,
    int InFlight,
    long SuccessCount,
    long FailureCount,
    long TokensUsed,
    DateTimeOffset? LastUsedAt,
    string? LastErrorSummary)
{
    /// <summary>Remaining cooldown relative to <paramref name="now"/>, or zero if the key is usable.</summary>
    public TimeSpan RemainingCooldown(DateTimeOffset now) =>
        CooldownUntil is { } until && until > now ? until - now : TimeSpan.Zero;

    /// <summary>
    /// Active per-scope (e.g. per-model) cooldowns on this key, empty when none are cooling.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> ScopedCooldowns { get; init; } =
        new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
}
