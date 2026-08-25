namespace LlmKeyPool.Policies;

/// <summary>
/// Ready-made <see cref="IKeyFailurePolicy"/> instances, one per provider.
/// </summary>
public static class KeyFailurePolicies
{
    /// <summary>
    /// Headers and <c>Retry-After</c> only. The safe default for a provider without a profile.
    /// </summary>
    public static IKeyFailurePolicy Generic { get; } = new QuotaAwareFailurePolicy(new QuotaPolicyProfile
    {
        Name = "generic",
    });

    /// <summary>
    /// Google Gemini. Daily quota is cooled until the next midnight Pacific, the clock Google's
    /// free-tier limits actually reset on.
    /// </summary>
    public static IKeyFailurePolicy Gemini { get; } = new QuotaAwareFailurePolicy(new QuotaPolicyProfile
    {
        Name = "gemini",
        DailyResetTimeZone = QuotaPolicyProfile.TryFindTimeZone("America/Los_Angeles", "Pacific Standard Time"),
        // Gemini's quota errors frequently omit the dimension, and its per-project windows are
        // long enough that a short guess retries straight back into an empty budget.
        UnknownCooldown = TimeSpan.FromMinutes(15),
    });

    /// <summary>
    /// OpenAI. Limits are rolling rather than calendar-based, so there is no daily reset clock;
    /// the reset headers carry the authoritative window.
    /// </summary>
    public static IKeyFailurePolicy OpenAI { get; } = new QuotaAwareFailurePolicy(new QuotaPolicyProfile
    {
        Name = "openai",
        ResetDurationHeaders = ["x-ratelimit-reset-tokens", "x-ratelimit-reset-requests"],
        UnknownCooldown = TimeSpan.FromMinutes(1),
        DailyCooldown = TimeSpan.FromHours(1),
    });

    /// <summary>Builds a policy from a custom profile.</summary>
    public static IKeyFailurePolicy FromProfile(QuotaPolicyProfile profile) =>
        new QuotaAwareFailurePolicy(profile);
}
