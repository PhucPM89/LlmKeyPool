namespace LlmKeyPool.Tests;

public class KeyPoolExecuteTests
{
    private sealed class ProviderError : Exception
    {
        internal ProviderError(string message) : base(message)
        {
        }
    }

    [Fact]
    public async Task Execute_rotates_onto_the_next_key_until_one_succeeds()
    {
        var (pool, _) = TestPool.Create(keyCount: 3);
        var tried = new List<string>();

        var result = await pool.ExecuteAsync(async (lease, _) =>
        {
            tried.Add(lease.Key.Id);

            if (tried.Count < 3)
            {
                lease.ReportFailure(429, message: "Quota exceeded: requests per minute");
                throw new ProviderError("429");
            }

            lease.ReportSuccess(tokensUsed: 128);
            return await Task.FromResult("ok");
        });

        Assert.Equal("ok", result);
        Assert.Equal(3, tried.Distinct().Count());

        var states = pool.Inspect();
        Assert.Equal(2, states.Count(state => state.Status == KeyStatus.Cooling));
        Assert.Equal(128, states.Single(state => state.KeyId == tried[^1]).TokensUsed);
    }

    [Fact]
    public async Task Execute_stops_at_MaxKeyAttempts_and_reports_the_provider_error()
    {
        var (pool, _) = TestPool.Create(keyCount: 5);

        var error = await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            pool.ExecuteAsync<string>((lease, _) =>
            {
                lease.ReportFailure(429, message: "Quota exceeded: requests per minute");
                throw new ProviderError("429");
            }, new ExecuteOptions { MaxKeyAttempts = 2 }));

        Assert.Equal(2, error.Attempts);
        Assert.Equal(2, error.KeysTried.Distinct().Count());
        Assert.IsType<ProviderError>(error.InnerException);

        // Only the keys actually tried were penalised.
        Assert.Equal(3, pool.Inspect().Count(state => state.Status == KeyStatus.Available));
    }

    [Fact]
    public async Task Execute_gives_up_when_the_pool_runs_dry_before_the_attempt_budget()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);

        var error = await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            pool.ExecuteAsync<string>((lease, _) =>
            {
                lease.ReportFailure(429, message: "Quota exceeded: requests per day");
                throw new ProviderError("429");
            }, new ExecuteOptions { MaxKeyAttempts = 5 }));

        Assert.Equal(2, error.Attempts);
        Assert.IsType<ProviderError>(error.InnerException);
    }

    [Fact]
    public async Task A_fatal_failure_is_not_retried_across_keys()
    {
        // A malformed request fails identically on every key. Rotating would burn the pool to
        // rediscover the caller's own bug.
        var (pool, _) = TestPool.Create(keyCount: 4);
        var attempts = 0;

        await Assert.ThrowsAsync<ProviderError>(() =>
            pool.ExecuteAsync<string>((lease, _) =>
            {
                attempts++;
                lease.ReportFailure(400, message: "invalid request payload");
                throw new ProviderError("400");
            }));

        Assert.Equal(1, attempts);
        Assert.All(pool.Inspect(), state => Assert.NotEqual(KeyStatus.Cooling, state.Status));
    }

    [Fact]
    public async Task An_unreported_throw_is_classified_by_the_pool_policy()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);

        await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            pool.ExecuteAsync<string>((_, _) => throw new HttpRequestException("connection reset"),
                new ExecuteOptions { MaxKeyAttempts = 2 }));

        // A transport fault rotates but must not penalise the credential.
        Assert.All(pool.Inspect(), state =>
        {
            Assert.Equal(KeyStatus.Available, state.Status);
            Assert.Equal(1, state.FailureCount);
        });
    }

    [Fact]
    public async Task Cancellation_propagates_and_is_not_treated_as_a_key_failure()
    {
        var (pool, _) = TestPool.Create(keyCount: 3);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.ExecuteAsync<string>((_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }, cancellationToken: cts.Token));

        Assert.All(pool.Inspect(), state => Assert.Equal(0, state.FailureCount));
    }

    [Fact]
    public async Task A_success_clears_an_earlier_failure_streak()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            pool.ExecuteAsync<string>((lease, _) =>
            {
                lease.ReportFailure(503, message: "upstream error");
                throw new ProviderError("503");
            }, new ExecuteOptions { MaxKeyAttempts = 1 }));

        Assert.Equal(1, pool.Inspect()[0].ConsecutiveFailures);

        await pool.ExecuteAsync((lease, _) =>
        {
            lease.ReportSuccess();
            return Task.FromResult(0);
        });

        Assert.Equal(0, pool.Inspect()[0].ConsecutiveFailures);
    }

    [Fact]
    public async Task A_lease_reports_success_when_the_delegate_returns_without_reporting()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        await pool.ExecuteAsync((_, _) => Task.FromResult("done"));

        var state = pool.Inspect()[0];
        Assert.Equal(1, state.SuccessCount);
        Assert.Equal(0, state.InFlight);
    }
}
