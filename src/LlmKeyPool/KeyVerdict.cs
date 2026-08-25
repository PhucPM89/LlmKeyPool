namespace LlmKeyPool;

/// <summary>
/// The result of classifying one attempt: what happened, and how long the key should sit out.
/// </summary>
public sealed record KeyVerdict
{
    /// <summary>Creates a verdict. A negative <paramref name="cooldown"/> is clamped to zero.</summary>
    public KeyVerdict(KeyOutcome outcome, TimeSpan cooldown, QuotaClass quotaClass, string? reason)
    {
        Outcome = outcome;
        Cooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
        QuotaClass = quotaClass;
        Reason = reason;
    }

    /// <summary>What the pool should do with the key.</summary>
    public KeyOutcome Outcome { get; }

    /// <summary>How long the key is unusable. <see cref="TimeSpan.Zero"/> leaves it available.</summary>
    public TimeSpan Cooldown { get; }

    /// <summary>Which budget the provider reported as exhausted.</summary>
    public QuotaClass QuotaClass { get; }

    /// <summary>Short, log-safe explanation.</summary>
    public string? Reason { get; }

    /// <summary>Whether the pool should move on to a different key.</summary>
    public bool ShouldRotate => Outcome is not (KeyOutcome.Success or KeyOutcome.Fatal);

    /// <summary>The call succeeded.</summary>
    public static KeyVerdict Success { get; } =
        new(KeyOutcome.Success, TimeSpan.Zero, QuotaClass.None, null);

    /// <summary>A transient fault. Rotate to another key without recording a cooldown.</summary>
    public static KeyVerdict Retryable(string reason) =>
        new(KeyOutcome.Transient, TimeSpan.Zero, QuotaClass.None, reason);

    /// <summary>Rate limited or out of budget. Cool the key down and rotate.</summary>
    public static KeyVerdict Rotate(TimeSpan cooldown, QuotaClass quotaClass, string reason)
    {
        var outcome = quotaClass is QuotaClass.RequestsPerDay or QuotaClass.TokensPerDay
            ? KeyOutcome.QuotaExhausted
            : KeyOutcome.RateLimited;

        return new KeyVerdict(outcome, cooldown, quotaClass, reason);
    }

    /// <summary>The credential is unusable. Withdraw it from the pool.</summary>
    public static KeyVerdict Disable(string reason, QuotaClass quotaClass = QuotaClass.Auth) =>
        new(KeyOutcome.Unauthorized, TimeSpan.Zero, quotaClass, reason);

    /// <summary>The request itself is wrong. Fail fast rather than burning the pool.</summary>
    public static KeyVerdict Fatal(string reason) =>
        new(KeyOutcome.Fatal, TimeSpan.Zero, QuotaClass.None, reason);

    /// <summary>The provider refused the content. Rotate, but do not blame the credential.</summary>
    public static KeyVerdict ContentRefused(string reason) =>
        new(KeyOutcome.ContentPolicy, TimeSpan.Zero, QuotaClass.None, reason);
}
