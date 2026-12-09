using LlmKeyPool.Policies;

namespace LlmKeyPool.Tests;

public class QuotaAwareFailurePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 5, 0, 0, TimeSpan.Zero);
    private static readonly ApiKey Key = new("AIzaSyTestKeyValue0000000000000000000000");

    [Fact]
    public void Retry_after_header_wins_over_the_profile_default()
    {
        var verdict = Classify(
            KeyFailurePolicies.Generic,
            429,
            headers: new Dictionary<string, string> { ["Retry-After"] = "42" },
            message: "rate limit reached: requests per minute");

        Assert.Equal(KeyOutcome.RateLimited, verdict.Outcome);
        Assert.Equal(QuotaClass.RequestsPerMinute, verdict.QuotaClass);
        Assert.Equal(TimeSpan.FromSeconds(47), verdict.Cooldown); // 42s hint + 5s safety cushion
    }

    [Fact]
    public void A_minute_limit_trusts_the_providers_own_number()
    {
        var verdict = Classify(
            KeyFailurePolicies.Gemini,
            429,
            message: "Resource exhausted: requests per minute. Please retry in 12.5s.");

        Assert.Equal(QuotaClass.RequestsPerMinute, verdict.QuotaClass);
        Assert.Equal(TimeSpan.FromSeconds(17.5), verdict.Cooldown);
    }

    [Fact]
    public void A_daily_limit_ignores_a_short_hint_and_waits_for_the_real_reset()
    {
        // The provider says 30 seconds; a spent daily budget does not refill in 30 seconds.
        var verdict = Classify(
            KeyFailurePolicies.Gemini,
            429,
            headers: new Dictionary<string, string> { ["Retry-After"] = "30" },
            message: "Quota exceeded: requests per day (RPD)");

        Assert.Equal(KeyOutcome.QuotaExhausted, verdict.Outcome);
        Assert.Equal(QuotaClass.RequestsPerDay, verdict.QuotaClass);

        // 05:00 UTC is 22:00 Pacific, so the reset is two hours out.
        Assert.Equal(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(5), verdict.Cooldown);
    }

    [Fact]
    public void An_unnamed_dimension_escalates_with_the_failure_streak()
    {
        var first = Classify(KeyFailurePolicies.Gemini, 429, message: "Resource exhausted", consecutiveFailures: 0);
        var third = Classify(KeyFailurePolicies.Gemini, 429, message: "Resource exhausted", consecutiveFailures: 2);

        Assert.Equal(QuotaClass.Unknown, first.QuotaClass);
        Assert.Equal(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(5), first.Cooldown);
        Assert.Equal(TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(5), third.Cooldown);
    }

    [Fact]
    public void A_stated_dimension_is_not_inflated_by_an_unrelated_failure_streak()
    {
        var verdict = Classify(
            KeyFailurePolicies.Gemini,
            429,
            message: "requests per minute exceeded",
            consecutiveFailures: 7);

        Assert.Equal(TimeSpan.FromSeconds(65) + TimeSpan.FromSeconds(5), verdict.Cooldown);
    }

    [Fact]
    public void Openai_reset_headers_are_read_as_durations()
    {
        var verdict = Classify(
            KeyFailurePolicies.OpenAI,
            429,
            headers: new Dictionary<string, string>
            {
                ["x-ratelimit-reset-tokens"] = "6m0s",
                ["x-ratelimit-reset-requests"] = "1s",
            },
            message: "Rate limit reached for tokens per minute");

        Assert.Equal(QuotaClass.TokensPerMinute, verdict.QuotaClass);
        Assert.Equal(TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(5), verdict.Cooldown);
    }

    [Fact]
    public void An_exhausted_balance_disables_the_key_rather_than_cooling_it()
    {
        var verdict = Classify(
            KeyFailurePolicies.OpenAI,
            429,
            message: "insufficient_quota: You exceeded your current quota");

        Assert.Equal(KeyOutcome.Unauthorized, verdict.Outcome);
        Assert.Equal(QuotaClass.Billing, verdict.QuotaClass);
        Assert.Equal(TimeSpan.Zero, verdict.Cooldown);
    }

    [Theory]
    [InlineData(401, KeyOutcome.Unauthorized)]
    [InlineData(402, KeyOutcome.Unauthorized)]
    [InlineData(403, KeyOutcome.Unauthorized)]
    [InlineData(500, KeyOutcome.Transient)]
    [InlineData(503, KeyOutcome.Transient)]
    [InlineData(408, KeyOutcome.Transient)]
    [InlineData(400, KeyOutcome.Fatal)]
    [InlineData(404, KeyOutcome.Fatal)]
    public void Status_codes_map_to_the_right_outcome(int status, KeyOutcome expected)
    {
        Assert.Equal(expected, Classify(KeyFailurePolicies.Generic, status, message: "boom").Outcome);
    }

    [Fact]
    public void A_quota_shaped_403_cools_the_key_instead_of_disabling_it_permanently()
    {
        // Some providers report a spent budget as 403. Disabling would retire a key that is
        // merely out of budget for the day.
        var verdict = Classify(
            KeyFailurePolicies.Generic,
            403,
            message: "Quota exceeded: requests per day");

        Assert.Equal(KeyOutcome.QuotaExhausted, verdict.Outcome);
        Assert.True(verdict.Cooldown > TimeSpan.Zero);
    }

    [Fact]
    public void A_content_refusal_rotates_without_blaming_the_credential()
    {
        var verdict = Classify(KeyFailurePolicies.Gemini, 400, message: "Blocked by safety settings");

        Assert.Equal(KeyOutcome.ContentPolicy, verdict.Outcome);
        Assert.Equal(TimeSpan.Zero, verdict.Cooldown);
        Assert.True(verdict.ShouldRotate);
    }

    [Fact]
    public void A_transport_failure_rotates_without_a_cooldown()
    {
        var context = new KeyFailureContext(
            Key, null, null, "connection reset", new HttpRequestException("connection reset"), 0, Now);

        var verdict = KeyFailurePolicies.Generic.Classify(in context);

        Assert.Equal(KeyOutcome.Transient, verdict.Outcome);
        Assert.Equal(TimeSpan.Zero, verdict.Cooldown);
    }

    [Fact]
    public void A_cooldown_never_exceeds_the_profile_ceiling()
    {
        var profile = new QuotaPolicyProfile { MaxCooldown = TimeSpan.FromMinutes(10) };
        var policy = KeyFailurePolicies.FromProfile(profile);

        var verdict = Classify(
            policy,
            429,
            headers: new Dictionary<string, string> { ["Retry-After"] = "86400" },
            message: "requests per minute");

        Assert.Equal(TimeSpan.FromMinutes(10), verdict.Cooldown);
    }

    [Fact]
    public void A_rate_limit_or_auth_error_is_not_misclassified_as_a_content_refusal()
    {
        var rateLimited = Classify(
            KeyFailurePolicies.Generic,
            429,
            message: "Blocked by safety quota enforcement: requests per minute");

        Assert.Equal(KeyOutcome.RateLimited, rateLimited.Outcome);
        Assert.Equal(QuotaClass.RequestsPerMinute, rateLimited.QuotaClass);

        var unauthorized = Classify(
            KeyFailurePolicies.Generic,
            401,
            message: "Key blocked by security policy");

        Assert.Equal(KeyOutcome.Unauthorized, unauthorized.Outcome);
    }

    [Fact]
    public void Anthropic_reset_headers_are_read_as_rfc3339_timestamps()
    {
        var verdict = Classify(
            KeyFailurePolicies.Anthropic,
            429,
            headers: new Dictionary<string, string>
            {
                ["anthropic-ratelimit-tokens-reset"] = "2026-06-15T05:02:30Z",
            },
            message: "Rate limit reached: tokens per minute");

        Assert.Equal(QuotaClass.TokensPerMinute, verdict.QuotaClass);
        Assert.Equal(TimeSpan.FromSeconds(155), verdict.Cooldown); // 150s + 5s safety
    }

    [Fact]
    public void Groq_reset_headers_without_seconds_are_parsed()
    {
        var verdict = Classify(
            KeyFailurePolicies.Groq,
            429,
            headers: new Dictionary<string, string>
            {
                ["x-ratelimit-reset-requests"] = "2m",
            },
            message: "Rate limit reached: requests per minute");

        Assert.Equal(QuotaClass.RequestsPerMinute, verdict.QuotaClass);
        Assert.Equal(TimeSpan.FromSeconds(125), verdict.Cooldown); // 120s + 5s safety
    }

    private static KeyVerdict Classify(
        IKeyFailurePolicy policy,
        int status,
        IDictionary<string, string>? headers = null,
        string? message = null,
        int consecutiveFailures = 0)
    {
        var context = new KeyFailureContext(
            Key,
            status,
            headers is null
                ? null
                : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
            message,
            null,
            consecutiveFailures,
            Now);

        return policy.Classify(in context);
    }
}
