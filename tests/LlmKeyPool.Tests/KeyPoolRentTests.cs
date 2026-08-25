using LlmKeyPool.Selection;

namespace LlmKeyPool.Tests;

public class KeyPoolRentTests
{
    [Fact]
    public async Task Round_robin_spreads_sequential_rents_evenly()
    {
        var (pool, _) = TestPool.Create(keyCount: 3);
        var handed = new List<string>();

        for (var i = 0; i < 6; i++)
        {
            await using var lease = await pool.RentAsync();
            handed.Add(lease.Key.Id);
        }

        Assert.Equal(3, handed.Distinct().Count());
        Assert.All(handed.GroupBy(id => id), group => Assert.Equal(2, group.Count()));
    }

    [Fact]
    public async Task Concurrent_rents_do_not_all_land_on_the_first_key()
    {
        // The cursor is reserved when the order is built, not when a response arrives. Advancing
        // it on completion would let every concurrent caller read the same value and stampede one
        // key while the rest of the pool sits idle.
        var (pool, _) = TestPool.Create(keyCount: 4, options => options.MaxConcurrencyPerKey = 1);

        var leases = await Task.WhenAll(Enumerable
            .Range(0, 4)
            .Select(async _ => await pool.RentAsync())
            .ToArray());

        try
        {
            Assert.Equal(4, leases.Select(lease => lease.Key.Id).Distinct().Count());
        }
        finally
        {
            foreach (var lease in leases)
            {
                await lease.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_cooling_key_is_skipped()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(30), QuotaClass.RequestsPerMinute, "test"));
        }

        var cooled = pool.Inspect().Single(state => state.Status == KeyStatus.Cooling);

        for (var i = 0; i < 4; i++)
        {
            await using var lease = await pool.RentAsync();
            Assert.NotEqual(cooled.KeyId, lease.Key.Id);
        }
    }

    [Fact]
    public async Task A_cooling_key_becomes_available_again_when_its_window_passes()
    {
        var (pool, time) = TestPool.Create(keyCount: 1);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(10), QuotaClass.RequestsPerMinute, "test"));
        }

        Assert.Equal(KeyStatus.Cooling, pool.Inspect()[0].Status);

        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);
        await using var next = await pool.RentAsync();
        Assert.NotNull(next.Key);
    }

    [Fact]
    public async Task Renting_from_an_all_cooling_pool_reports_when_the_wait_ends()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);

        for (var i = 0; i < 2; i++)
        {
            await using var lease = await pool.RentAsync();
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(i == 0 ? 45 : 20), QuotaClass.TokensPerMinute, "test"));
        }

        var error = await Assert.ThrowsAsync<NoKeyAvailableException>(async () => await pool.RentAsync());

        Assert.Equal("test", error.PoolName);
        Assert.Equal(TestPool.Start.AddMinutes(20), error.EarliestAvailableAt);
        Assert.Equal(2, error.States.Count);
        Assert.All(error.States, state => Assert.Equal(KeyStatus.Cooling, state.Status));
    }

    [Fact]
    public async Task MaxWait_lets_a_caller_wait_out_a_cooldown()
    {
        var (pool, time) = TestPool.Create(keyCount: 1);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(5), QuotaClass.RequestsPerMinute, "test"));
        }

        var pending = pool.RentAsync(new RentOptions { MaxWait = TimeSpan.FromMinutes(10) }).AsTask();
        Assert.False(pending.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        await using var granted = await pending;
        Assert.NotNull(granted.Key);
    }

    [Fact]
    public async Task A_disabled_key_is_never_handed_out()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Disable("invalid credential"));
        }

        var disabled = pool.Inspect().Single(state => state.Status == KeyStatus.Disabled);

        for (var i = 0; i < 4; i++)
        {
            await using var lease = await pool.RentAsync();
            Assert.NotEqual(disabled.KeyId, lease.Key.Id);
        }
    }

    [Fact]
    public async Task Per_key_concurrency_is_capped()
    {
        var (pool, _) = TestPool.Create(keyCount: 1, options => options.MaxConcurrencyPerKey = 2);

        var first = await pool.RentAsync();
        var second = await pool.RentAsync();

        var third = pool.RentAsync().AsTask();
        Assert.False(third.IsCompleted);
        Assert.Equal(2, pool.Inspect()[0].InFlight);

        await first.DisposeAsync();

        await using var granted = await third;
        Assert.Equal(2, pool.Inspect()[0].InFlight);

        await second.DisposeAsync();
    }

    [Fact]
    public async Task RequireTag_restricts_the_candidate_set()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("paid-key-value-0000000000000000")
            {
                Tags = new Dictionary<string, string> { ["tier"] = "paid" },
            });
            options.AddKey(new ApiKey("free-key-value-0000000000000000")
            {
                Tags = new Dictionary<string, string> { ["tier"] = "free" },
            });
        });

        for (var i = 0; i < 3; i++)
        {
            await using var lease = await pool.RentAsync(new RentOptions { RequireTag = "tier=paid" });
            Assert.Equal("paid", lease.Key.Tags["tier"]);
        }
    }

    [Fact]
    public async Task Least_recently_used_prefers_the_key_left_alone_longest()
    {
        var (pool, time) = TestPool.Create(keyCount: 3, options => options.Selector = KeySelectors.LeastRecentlyUsed);

        string firstId;
        await using (var lease = await pool.RentAsync())
        {
            firstId = lease.Key.Id;
        }

        time.Advance(TimeSpan.FromSeconds(1));

        await using var second = await pool.RentAsync();
        Assert.NotEqual(firstId, second.Key.Id);
    }

    [Fact]
    public void A_pool_with_no_keys_fails_at_construction()
    {
        var options = new KeyPoolOptions();

        var error = Assert.Throws<ArgumentException>(() => new KeyPool("empty", options));
        Assert.Contains("no keys", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
