using System.Globalization;
using System.Text.RegularExpressions;

namespace LlmKeyPool.Policies;

/// <summary>
/// Parsers for the wire signals providers use to describe a rate limit.
/// </summary>
/// <remarks>
/// Exposed publicly so a custom <see cref="IKeyFailurePolicy"/> can reuse them instead of
/// re-deriving the same regexes.
/// </remarks>
public static partial class ProviderSignals
{
    /// <summary>
    /// Parses a Go-style duration as used by OpenAI's <c>x-ratelimit-reset-*</c> headers and by
    /// Groq and Gemini error text: <c>58.09s</c>, <c>3m50.688s</c>, <c>6m0s</c>, <c>1h2m3s</c>, <c>88ms</c>.
    /// </summary>
    public static bool TryParseDuration(string? text, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = DurationPattern().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var total =
            TimeSpan.FromHours(ParseNumber(match.Groups["h"].Value)) +
            TimeSpan.FromMinutes(ParseNumber(match.Groups["m"].Value)) +
            TimeSpan.FromSeconds(ParseNumber(match.Groups["s"].Value)) +
            TimeSpan.FromMilliseconds(ParseNumber(match.Groups["ms"].Value));

        duration = total;
        return duration > TimeSpan.Zero;
    }

    /// <summary>
    /// Extracts the wait hint providers embed in <c>429</c> error text — Gemini's
    /// <c>"Please retry in 58.09s"</c>, Groq's <c>"try again in 3m50.688s"</c>.
    /// </summary>
    /// <remarks>
    /// Anchored on the surrounding phrase on purpose. Scanning a whole error message for anything
    /// shaped like a duration matches model names and token counts as readily as real hints.
    /// </remarks>
    public static bool TryParseRetryHint(string? message, out TimeSpan delay)
    {
        delay = default;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var match = RetryHintPattern().Match(message);
        return match.Success && TryParseDuration(match.Groups["d"].Value, out delay);
    }

    /// <summary>
    /// Parses a <c>Retry-After</c> header in either supported form: delta-seconds, or an HTTP-date
    /// which is converted to a delay relative to <paramref name="now"/>.
    /// </summary>
    public static bool TryParseRetryAfter(string? value, DateTimeOffset now, out TimeSpan delay)
    {
        delay = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            delay = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return delay > TimeSpan.Zero;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var when))
        {
            delay = when - now;
            return delay > TimeSpan.Zero;
        }

        return false;
    }

    /// <summary>
    /// Parses an absolute reset timestamp, as used by Anthropic's
    /// <c>anthropic-ratelimit-*-reset</c> headers (RFC 3339).
    /// </summary>
    public static bool TryParseResetTimestamp(string? value, DateTimeOffset now, out TimeSpan delay)
    {
        delay = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var when))
        {
            return false;
        }

        delay = when - now;
        return delay > TimeSpan.Zero;
    }

    /// <summary>
    /// Infers which budget was exhausted from the provider's error text.
    /// </summary>
    /// <remarks>
    /// Returns <see cref="QuotaClass.Unknown"/> when the text names no dimension. Callers must not
    /// treat that as "probably per-minute": guessing short recreates a refill-drain loop that
    /// hammers a spent key indefinitely.
    /// </remarks>
    public static QuotaClass ClassifyQuota(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return QuotaClass.Unknown;
        }

        var text = message.ToLowerInvariant();

        if (BillingPattern().IsMatch(text))
        {
            return QuotaClass.Billing;
        }

        var perDay = DailyPattern().IsMatch(text);
        var perMinute = MinutePattern().IsMatch(text);
        var tokens = TokenDimensionPattern().IsMatch(text);

        if (perDay)
        {
            return tokens ? QuotaClass.TokensPerDay : QuotaClass.RequestsPerDay;
        }

        if (perMinute)
        {
            return tokens ? QuotaClass.TokensPerMinute : QuotaClass.RequestsPerMinute;
        }

        if (ConcurrencyPattern().IsMatch(text))
        {
            return QuotaClass.Concurrency;
        }

        return QuotaClass.Unknown;
    }

    /// <summary>
    /// Detects a refusal on content-policy grounds, which should not penalise the credential.
    /// </summary>
    public static bool IsContentRefusal(string? message) =>
        !string.IsNullOrWhiteSpace(message) && ContentPolicyPattern().IsMatch(message);

    /// <summary>
    /// The next occurrence of local midnight in <paramref name="timeZone"/>, strictly after
    /// <paramref name="now"/>. Used for providers whose daily quota resets on their own clock
    /// rather than on UTC.
    /// </summary>
    public static DateTimeOffset NextDailyReset(DateTimeOffset now, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var local = TimeZoneInfo.ConvertTime(now, timeZone);
        var midnight = local.Date.AddDays(1);

        // Around a DST transition the nominal midnight may not exist, or may exist twice.
        // Walking forward from an unambiguous instant keeps the result strictly in the future.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var candidate = midnight.AddDays(attempt);
            if (timeZone.IsInvalidTime(candidate))
            {
                continue;
            }

            var offset = timeZone.GetUtcOffset(candidate);
            var result = new DateTimeOffset(candidate, offset);
            if (result > now)
            {
                return result;
            }
        }

        return now.AddDays(1);
    }

    /// <summary>
    /// Parses proactive rate-limit headroom from provider response headers (OpenAI
    /// <c>x-ratelimit-*</c> and Anthropic <c>anthropic-ratelimit-*</c>).
    /// </summary>
    public static bool TryParseRateLimitFeedback(
        IReadOnlyDictionary<string, string>? headers,
        DateTimeOffset now,
        out RateLimitFeedback feedback)
    {
        feedback = default!;
        if (headers is null || headers.Count == 0)
        {
            return false;
        }

        var reqLimit = TryReadLong(headers, "x-ratelimit-limit-requests", "anthropic-ratelimit-requests-limit");
        var reqRemaining = TryReadLong(headers, "x-ratelimit-remaining-requests", "anthropic-ratelimit-requests-remaining");
        var reqReset = TryReadReset(headers, now, "x-ratelimit-reset-requests", "anthropic-ratelimit-requests-reset");

        var tokLimit = TryReadLong(headers, "x-ratelimit-limit-tokens", "anthropic-ratelimit-tokens-limit");
        var tokRemaining = TryReadLong(headers, "x-ratelimit-remaining-tokens", "anthropic-ratelimit-tokens-remaining");
        var tokReset = TryReadReset(headers, now, "x-ratelimit-reset-tokens", "anthropic-ratelimit-tokens-reset");

        var inTokLimit = TryReadLong(headers, "anthropic-ratelimit-input-tokens-limit");
        var inTokRemaining = TryReadLong(headers, "anthropic-ratelimit-input-tokens-remaining");
        var inTokReset = TryReadReset(headers, now, "anthropic-ratelimit-input-tokens-reset");

        var outTokLimit = TryReadLong(headers, "anthropic-ratelimit-output-tokens-limit");
        var outTokRemaining = TryReadLong(headers, "anthropic-ratelimit-output-tokens-remaining");
        var outTokReset = TryReadReset(headers, now, "anthropic-ratelimit-output-tokens-reset");

        if (reqLimit is null && reqRemaining is null && reqReset is null &&
            tokLimit is null && tokRemaining is null && tokReset is null &&
            inTokLimit is null && inTokRemaining is null && inTokReset is null &&
            outTokLimit is null && outTokRemaining is null && outTokReset is null)
        {
            return false;
        }

        feedback = new RateLimitFeedback
        {
            RequestsLimit = reqLimit,
            RequestsRemaining = reqRemaining,
            RequestsResetAt = reqReset,
            TokensLimit = tokLimit,
            TokensRemaining = tokRemaining,
            TokensResetAt = tokReset,
            InputTokensLimit = inTokLimit,
            InputTokensRemaining = inTokRemaining,
            InputTokensResetAt = inTokReset,
            OutputTokensLimit = outTokLimit,
            OutputTokensRemaining = outTokRemaining,
            OutputTokensResetAt = outTokReset,
        };
        return true;
    }

    private static long? TryReadLong(IReadOnlyDictionary<string, string> headers, params string[] names)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValue(name, out var raw) &&
                long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= 0)
            {
                return parsed;
            }
        }

        return null;
    }

    private static DateTimeOffset? TryReadReset(
        IReadOnlyDictionary<string, string> headers,
        DateTimeOffset now,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (!headers.TryGetValue(name, out var raw) || string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (TryParseDuration(raw, out var duration))
            {
                return now + duration;
            }

            if (TryParseResetTimestamp(raw, now, out var until))
            {
                return now + until;
            }
        }

        return null;
    }

    private static double ParseNumber(string value) =>
        string.IsNullOrEmpty(value)
            ? 0
            : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    [GeneratedRegex(
        @"(?=\d+(?:\.\d+)?(?:h|ms|m|s))(?:(?<h>\d+(?:\.\d+)?)h)?(?:(?<m>\d+(?:\.\d+)?)m(?!s))?(?:(?<s>\d+(?:\.\d+)?)s)?(?:(?<ms>\d+(?:\.\d+)?)ms)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(
        @"(?:retry|try again|retry after|available again)\s*(?:in|after)?\s*(?<d>\d+(?:\.\d+)?(?:h|ms|m|s)(?:\d+(?:\.\d+)?(?:ms|m|s))*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryHintPattern();

    [GeneratedRegex(
        @"\b(?:tpd|rpd)\b|tokens? per day|requests? per day|per[- ]day|daily (?:free )?(?:allocation|quota|limit)|neurons",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DailyPattern();

    [GeneratedRegex(
        @"\b(?:tpm|rpm|itpm|otpm)\b|tokens? per minute|requests? per minute|per[- ]minute",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MinutePattern();

    [GeneratedRegex(
        @"\b(?:tpd|tpm|itpm|otpm)\b|tokens?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenDimensionPattern();

    [GeneratedRegex(
        @"concurrent|too many (?:active|parallel)|simultaneous",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConcurrencyPattern();

    [GeneratedRegex(
        @"insufficient_quota|insufficient quota|exceeded your current quota|billing|credit|payment required|out of credits|enforced_spend_limit_reached|spend[_ ]limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BillingPattern();

    [GeneratedRegex(
        @"content[_ ]filter|safety|harm_category|prohibited content|blocked by (?:safety|content|moderation|policy)|violates (?:our |the )?(?:usage |content |safety )?(?:polic|guideline|terms)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContentPolicyPattern();
}
