using LlmKeyPool.Policies;

namespace LlmKeyPool.Tests;

public class ProviderSignalsTests
{
    [Theory]
    [InlineData("58.09s", 58.09)]
    [InlineData("3m50.688s", 230.688)]
    [InlineData("6m0s", 360)]
    [InlineData("1h2m3s", 3723)]
    [InlineData("2h30m0s", 9000)]
    [InlineData("5m", 300)]
    [InlineData("2h", 7200)]
    [InlineData("1h30m", 5400)]
    [InlineData("1m500ms", 60.5)]
    public void TryParseDuration_reads_go_style_durations(string text, double expectedSeconds)
    {
        Assert.True(ProviderSignals.TryParseDuration(text, out var duration));
        Assert.Equal(expectedSeconds, duration.TotalSeconds, precision: 3);
    }

    [Fact]
    public void TryParseDuration_does_not_read_milliseconds_as_minutes()
    {
        Assert.True(ProviderSignals.TryParseDuration("88ms", out var duration));
        Assert.Equal(88, duration.TotalMilliseconds);
    }

    [Theory]
    [InlineData("Please retry in 58.09s.", 58.09)]
    [InlineData("Rate limit reached. Please try again in 3m50.688s.", 230.688)]
    [InlineData("Please retry in 250ms.", 0.25)]
    [InlineData("Please try again in 5m.", 300)]
    public void TryParseRetryHint_reads_the_wait_providers_embed_in_error_text(string message, double expectedSeconds)
    {
        Assert.True(ProviderSignals.TryParseRetryHint(message, out var delay));
        Assert.Equal(expectedSeconds, delay.TotalSeconds, precision: 3);
    }

    [Fact]
    public void TryParseRetryHint_ignores_durations_that_are_not_wait_hints()
    {
        // A free scan for anything duration-shaped would match the model name and cool the key
        // for four seconds on a message that never mentioned a wait.
        Assert.False(ProviderSignals.TryParseRetryHint("quota exceeded for model gpt-4s", out _));
    }

    [Fact]
    public void TryParseRetryAfter_reads_delta_seconds()
    {
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.True(ProviderSignals.TryParseRetryAfter("120", now, out var delay));
        Assert.Equal(TimeSpan.FromSeconds(120), delay);
    }

    [Fact]
    public void TryParseRetryAfter_reads_an_http_date_as_a_relative_delay()
    {
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.True(ProviderSignals.TryParseRetryAfter("Sun, 01 Mar 2026 12:05:00 GMT", now, out var delay));
        Assert.Equal(TimeSpan.FromMinutes(5), delay);
    }

    [Theory]
    [InlineData("Quota exceeded: requests per day (RPD)", QuotaClass.RequestsPerDay)]
    [InlineData("Limit reached for tokens per day", QuotaClass.TokensPerDay)]
    [InlineData("Rate limit reached: TPM", QuotaClass.TokensPerMinute)]
    [InlineData("Too many requests per minute", QuotaClass.RequestsPerMinute)]
    [InlineData("You have used your daily free allocation of neurons", QuotaClass.RequestsPerDay)]
    [InlineData("Too many concurrent requests", QuotaClass.Concurrency)]
    [InlineData("insufficient_quota: exceeded your current quota", QuotaClass.Billing)]
    [InlineData("Resource exhausted", QuotaClass.Unknown)]
    public void ClassifyQuota_reads_the_dimension_from_the_error_text(string message, QuotaClass expected)
    {
        Assert.Equal(expected, ProviderSignals.ClassifyQuota(message));
    }

    [Fact]
    public void NextDailyReset_lands_on_the_next_local_midnight_not_utc_midnight()
    {
        var pacific = QuotaPolicyProfile.TryFindTimeZone("America/Los_Angeles", "Pacific Standard Time");
        Assert.NotNull(pacific);

        // 2026-06-15 05:00 UTC is 2026-06-14 22:00 in Pacific daylight time, so the next reset is
        // two hours away — not the 19 hours a UTC-midnight assumption would produce.
        var now = new DateTimeOffset(2026, 6, 15, 5, 0, 0, TimeSpan.Zero);
        var reset = ProviderSignals.NextDailyReset(now, pacific);

        Assert.Equal(TimeSpan.FromHours(2), reset - now);
    }

    [Fact]
    public void NextDailyReset_stays_in_the_future_across_a_dst_transition()
    {
        var pacific = QuotaPolicyProfile.TryFindTimeZone("America/Los_Angeles", "Pacific Standard Time");
        Assert.NotNull(pacific);

        // Spring-forward morning in Pacific time: 2026-03-08.
        var now = new DateTimeOffset(2026, 3, 8, 18, 0, 0, TimeSpan.Zero);
        var reset = ProviderSignals.NextDailyReset(now, pacific);

        Assert.True(reset > now);
        Assert.True(reset - now <= TimeSpan.FromHours(25));
    }

    [Theory]
    [InlineData("Blocked by safety settings", true)]
    [InlineData("finish_reason: content_filter", true)]
    [InlineData("Request violates our usage policy", true)]
    [InlineData("Rate limit reached", false)]
    [InlineData("Request blocked by rate limit", false)]
    [InlineData("Key violates project quota", false)]
    public void IsContentRefusal_separates_policy_refusals_from_quota_failures(string message, bool expected)
    {
        Assert.Equal(expected, ProviderSignals.IsContentRefusal(message));
    }
}
