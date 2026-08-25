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

        // "88ms" must not be read as 88 minutes followed by a stray "s".
        if (match.Groups["ms"].Success)
        {
            duration = TimeSpan.FromMilliseconds(ParseNumber(match.Groups["ms"].Value));
            return duration > TimeSpan.Zero;
        }

        var total =
            TimeSpan.FromHours(ParseNumber(match.Groups["h"].Value)) +
            TimeSpan.FromMinutes(ParseNumber(match.Groups["m"].Value)) +
            TimeSpan.FromSeconds(ParseNumber(match.Groups["s"].Value));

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
    /// Detects a refusal on content-policy grounds, which no amount of key rotation fixes.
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

    private static double ParseNumber(string value) =>
        string.IsNullOrEmpty(value)
            ? 0
            : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    [GeneratedRegex(
        @"(?:(?<h>\d+(?:\.\d+)?)h)?(?:(?<m>\d+(?:\.\d+)?)m(?!s))?(?:(?<s>\d+(?:\.\d+)?)s)|(?<ms>\d+(?:\.\d+)?)ms",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(
        @"(?:retry|try again|retry after|available again)\s*(?:in|after)?\s*(?<d>\d+(?:\.\d+)?(?:h|m|s|ms)(?:\d+(?:\.\d+)?(?:m|s|ms))*)",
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
        @"insufficient_quota|insufficient quota|exceeded your current quota|billing|credit|payment required|out of credits",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BillingPattern();

    [GeneratedRegex(
        @"content[_ ]filter|safety|harm_category|blocked by|prohibited content|violates",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContentPolicyPattern();
}
