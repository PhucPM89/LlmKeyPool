namespace LlmKeyPool;

/// <summary>
/// Proactive rate-limit headroom reported by a provider on a successful response (such as
/// <c>x-ratelimit-remaining-*</c> or <c>anthropic-ratelimit-*-remaining</c> headers).
/// </summary>
public sealed record RateLimitFeedback
{
    /// <summary>Maximum requests allowed in the current window, if reported.</summary>
    public long? RequestsLimit { get; init; }

    /// <summary>Remaining requests in the current window, if reported.</summary>
    public long? RequestsRemaining { get; init; }

    /// <summary>When the request window resets, if reported.</summary>
    public DateTimeOffset? RequestsResetAt { get; init; }

    /// <summary>Maximum total tokens allowed in the current window, if reported.</summary>
    public long? TokensLimit { get; init; }

    /// <summary>Remaining total tokens in the current window, if reported.</summary>
    public long? TokensRemaining { get; init; }

    /// <summary>When the total-token window resets, if reported.</summary>
    public DateTimeOffset? TokensResetAt { get; init; }

    /// <summary>Maximum input tokens allowed in the current window, if reported separately (e.g. Anthropic).</summary>
    public long? InputTokensLimit { get; init; }

    /// <summary>Remaining input tokens in the current window, if reported separately.</summary>
    public long? InputTokensRemaining { get; init; }

    /// <summary>When the input-token window resets, if reported.</summary>
    public DateTimeOffset? InputTokensResetAt { get; init; }

    /// <summary>Maximum output tokens allowed in the current window, if reported separately (e.g. Anthropic).</summary>
    public long? OutputTokensLimit { get; init; }

    /// <summary>Remaining output tokens in the current window, if reported separately.</summary>
    public long? OutputTokensRemaining { get; init; }

    /// <summary>When the output-token window resets, if reported.</summary>
    public DateTimeOffset? OutputTokensResetAt { get; init; }

    /// <summary>
    /// Normalized remaining capacity in <c>[0, 1]</c> without expiration checking.
    /// Prefer <see cref="HeadroomRatioAt"/> when routing so expired windows are treated as refilled.
    /// </summary>
    public double? HeadroomRatio => HeadroomRatioAt(DateTimeOffset.MinValue);

    /// <summary>
    /// Normalized remaining capacity in <c>[0, 1]</c> at <paramref name="now"/>, treating any
    /// dimension whose reset timestamp has already passed as refilled (<c>1.0</c>).
    /// </summary>
    public double? HeadroomRatioAt(DateTimeOffset now)
    {
        double? tightest = null;

        Consider(RequestsLimit, RequestsRemaining, RequestsResetAt, now, ref tightest);
        Consider(TokensLimit, TokensRemaining, TokensResetAt, now, ref tightest);
        Consider(InputTokensLimit, InputTokensRemaining, InputTokensResetAt, now, ref tightest);
        Consider(OutputTokensLimit, OutputTokensRemaining, OutputTokensResetAt, now, ref tightest);

        return tightest;
    }

    /// <summary>
    /// Returns the latest reset instant among any dimension whose remaining count has hit zero
    /// and whose reset timestamp is still in the future relative to <paramref name="now"/>.
    /// </summary>
    public DateTimeOffset? ExhaustedUntil(DateTimeOffset now)
    {
        DateTimeOffset? until = null;

        ConsiderExhausted(RequestsRemaining, RequestsResetAt, now, ref until);
        ConsiderExhausted(TokensRemaining, TokensResetAt, now, ref until);
        ConsiderExhausted(InputTokensRemaining, InputTokensResetAt, now, ref until);
        ConsiderExhausted(OutputTokensRemaining, OutputTokensResetAt, now, ref until);

        return until;
    }

    private static void Consider(
        long? limit,
        long? remaining,
        DateTimeOffset? resetAt,
        DateTimeOffset now,
        ref double? tightest)
    {
        if (limit is not > 0 || remaining is not >= 0)
        {
            return;
        }

        // Once the window reset has passed, the provider has refilled this dimension.
        var ratio = resetAt is { } reset && reset <= now
            ? 1.0
            : Math.Clamp((double)remaining.Value / limit.Value, 0.0, 1.0);

        tightest = tightest is null ? ratio : Math.Min(tightest.Value, ratio);
    }

    private static void ConsiderExhausted(
        long? remaining,
        DateTimeOffset? resetAt,
        DateTimeOffset now,
        ref DateTimeOffset? until)
    {
        if (remaining is <= 0 && resetAt is { } reset && reset > now)
        {
            until = until is null || reset > until ? reset : until;
        }
    }
}
