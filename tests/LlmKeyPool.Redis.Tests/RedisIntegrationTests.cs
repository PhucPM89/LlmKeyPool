using LlmKeyPool.Policies;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace LlmKeyPool.Redis.Tests;

/// <summary>
/// Real Redis container integration tests executing <see cref="RedisKeyPoolCoordinator.MergeAndPublishLua"/>
/// inside Redis's embedded Lua 5.1 engine. Runs automatically when <c>LLMKEYPOOL_REDIS_INTEGRATION=1</c>
/// (enabled on Linux CI runners with Docker) and exits cleanly otherwise.
/// </summary>
public class RedisIntegrationTests
{
    [Fact]
    public async Task Real_redis_Lua_CRDT_syncs_cooldown_and_clears_on_reinstate_across_two_pools()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LLMKEYPOOL_REDIS_INTEGRATION"), "1", StringComparison.Ordinal))
        {
            return;
        }

        await using var container = new RedisBuilder()
            .WithImage("redis:7-alpine")
            .Build();

        await container.StartAsync();

        using var mux = await ConnectionMultiplexer.ConnectAsync(container.GetConnectionString());
        using var coordinator = new RedisKeyPoolCoordinator(mux, new RedisKeyPoolCoordinatorOptions
        {
            KeyPrefix = $"it-{Guid.NewGuid():N}",
            AntiEntropyInterval = TimeSpan.Zero,
        });

        using var podA = BuildPool("cluster-test", coordinator);
        using var podB = BuildPool("cluster-test", coordinator);

        // Pod A cools key 1 -> Lua script atomically merges & broadcasts over Redis Pub/Sub.
        string cooledKeyId;
        await using (var lease = await podA.RentAsync())
        {
            cooledKeyId = lease.Key.Id;
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(4), QuotaClass.RequestsPerDay, "rpd"));
        }

        await WaitUntilAsync(() => podB.Inspect().Single(s => s.KeyId == cooledKeyId).Status == KeyStatus.Cooling);

        // Pod B reinstates -> Lua script clears cd:* / cdt:* fields and broadcasts Reinstate.
        Assert.True(podB.Reinstate(cooledKeyId));
        await WaitUntilAsync(() => podA.Inspect().Single(s => s.KeyId == cooledKeyId).Status == KeyStatus.Available);

        // Fresh Pod C fetches cluster state -> must NOT resurrect the cleared cooldown.
        using var podC = BuildPool("cluster-test", coordinator);
        await using var leaseC = await podC.RentAsync();
        Assert.Equal(KeyStatus.Available, podC.Inspect().Single(s => s.KeyId == cooledKeyId).Status);
    }

    private static KeyPool BuildPool(string name, RedisKeyPoolCoordinator coordinator)
    {
        var options = new KeyPoolOptions
        {
            FailurePolicy = KeyFailurePolicies.Generic,
        };
        options.AddKey("sk-redis-key-1-0000000000000000");
        options.AddKey("sk-redis-key-2-0000000000000000");
        options.CoordinateWith(coordinator);
        return new KeyPool(name, options);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.True(condition(), "Timed out waiting for Redis Pub/Sub convergence.");
            }

            await Task.Delay(25);
        }
    }
}
