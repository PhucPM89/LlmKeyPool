namespace LlmKeyPool.Policies;

/// <summary>
/// The provider-specific knobs <see cref="QuotaAwareFailurePolicy"/> reads. One profile per
/// provider; the classification algorithm itself is shared.
/// </summary>
public sealed record QuotaPolicyProfile
{
    /// <summary>Name used in verdict reasons and logs.</summary>
    public string Name { get; init; } = "generic";

    /// <summary>
    /// The clock a daily quota resets on. When set, a day-class failure cools the key until the
    /// next local midnight in this zone rather than for a fixed span.
    /// </summary>
    /// <remarks>
    /// Gemini's free-tier daily quota resets at midnight Pacific — not UTC, and not the caller's
    /// local time. Waiting a flat 24 hours wastes most of a day; waiting an hour retries into a
    /// still-empty budget.
    /// </remarks>
    public TimeZoneInfo? DailyResetTimeZone { get; init; }

    /// <summary>Cooldown for a day-class failure when <see cref="DailyResetTimeZone"/> is not set.</summary>
    public TimeSpan DailyCooldown { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Cooldown for a minute-class failure when the provider gave no hint.</summary>
    public TimeSpan MinuteCooldown { get; init; } = TimeSpan.FromSeconds(65);

    /// <summary>Cooldown for a concurrency-class failure when the provider gave no hint.</summary>
    public TimeSpan ConcurrencyCooldown { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Base cooldown when the provider rate limited the key without naming a dimension.
    /// Doubles with each consecutive failure, up to <see cref="MaxCooldown"/>.
    /// </summary>
    /// <remarks>
    /// Escalation applies to this class only. When the provider did state a dimension, its own
    /// window is authoritative and must not be inflated by an unrelated failure streak.
    /// </remarks>
    public TimeSpan UnknownCooldown { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Cushion added to every computed cooldown, to land after the reset rather than on it.</summary>
    public TimeSpan Safety { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound on any single cooldown.</summary>
    public TimeSpan MaxCooldown { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether an exhausted balance disables the key instead of cooling it.
    /// Waiting does not refill a prepaid account.
    /// </summary>
    public bool DisableOnBilling { get; init; } = true;

    /// <summary>Headers holding a *duration* until reset, most specific first.</summary>
    public IReadOnlyList<string> ResetDurationHeaders { get; init; } = [];

    /// <summary>Headers holding an *absolute timestamp* of reset, most specific first.</summary>
    public IReadOnlyList<string> ResetTimestampHeaders { get; init; } = [];

    /// <summary>
    /// Resolves an IANA time zone, tolerating hosts without the matching database entry.
    /// Returns <see langword="null"/> rather than throwing, so a profile degrades to a fixed
    /// <see cref="DailyCooldown"/> instead of failing at startup.
    /// </summary>
    public static TimeZoneInfo? TryFindTimeZone(string ianaId, string? windowsFallbackId = null)
    {
        foreach (var id in new[] { ianaId, windowsFallbackId })
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                // Try the next candidate.
            }
            catch (InvalidTimeZoneException)
            {
                // Corrupt entry in the host's time zone database.
            }
        }

        return null;
    }
}
