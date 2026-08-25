using System.Net;
using LlmKeyPool.Policies;

namespace LlmKeyPool.Tests;

public class HttpLeaseExtensionsTests
{
    [Fact]
    public void Header_flattening_covers_response_and_content_headers()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{}"),
        };
        response.Headers.Add("Retry-After", "42");
        response.Headers.Add("x-ratelimit-reset-tokens", "6m0s");

        var headers = response.ToHeaderDictionary();

        Assert.Equal("42", headers["retry-after"]);
        Assert.Equal("6m0s", headers["X-RateLimit-Reset-Tokens"]);
        Assert.Contains("Content-Type", headers.Keys);
    }

    [Fact]
    public void Repeated_headers_are_joined()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.Add("Warning", "199 - \"first\"");
        response.Headers.Add("Warning", "199 - \"second\"");

        Assert.Contains(", ", response.ToHeaderDictionary()["Warning"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reporting_a_response_applies_the_cooldown_the_headers_imply()
    {
        var (pool, _) = TestPool.Create(keyCount: 2, options => options.FailurePolicy = KeyFailurePolicies.OpenAI);

        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.Add("x-ratelimit-reset-tokens", "6m0s");

        await using (var lease = await pool.RentAsync())
        {
            var verdict = lease.ReportFailure(response, "Rate limit reached for tokens per minute");

            Assert.Equal(QuotaClass.TokensPerMinute, verdict.QuotaClass);
            Assert.Equal(TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(5), verdict.Cooldown);
        }

        var cooled = pool.Inspect().Single(state => state.Status == KeyStatus.Cooling);
        Assert.Equal(TestPool.Start.AddMinutes(6).AddSeconds(5), cooled.CooldownUntil);
    }

    [Fact]
    public async Task A_missing_body_falls_back_to_the_reason_phrase()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        using var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);

        await using var lease = await pool.RentAsync();
        var verdict = lease.ReportFailure(response);

        Assert.Equal(KeyOutcome.Unauthorized, verdict.Outcome);
    }
}
