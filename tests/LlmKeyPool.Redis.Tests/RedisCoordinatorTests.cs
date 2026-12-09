using System.Collections.Concurrent;
using System.Text.Json;
using LlmKeyPool.Coordination;
using LlmKeyPool.Policies;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Redis.Tests;

public class RedisCoordinatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 6, 15, 5, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ResolveFields_produces_distinct_keys_for_global_scoped_and_status_mutations()
    {
        var globalCd = new KeyPoolMutation
        {
            PoolName = "gemini",
            KeyId = "AIza~1111",
            Kind = KeyMutationKind.Cooldown,
            CooldownUntilTicks = Start.AddHours(6).UtcTicks,
        };
        var scopedCd = globalCd with { Scope = "Gemini-2.5-Pro" };
        var disable = new KeyPoolMutation
        {
            PoolName = "gemini",
            KeyId = "AIza~1111",
            Kind = KeyMutationKind.Disable,
            TimestampTicks = Start.UtcTicks,
        };

        var g = RedisKeyPoolCoordinator.ResolveFields(globalCd);
        var s = RedisKeyPoolCoordinator.ResolveFields(scopedCd);
        var d = RedisKeyPoolCoordinator.ResolveFields(disable);

        Assert.Equal("cdt:AIza~1111", g.TicksField);
        Assert.Equal("cd:AIza~1111", g.PayloadField);
        Assert.Equal("cdt:AIza~1111:gemini-2.5-pro", s.TicksField);
        Assert.Equal("cd:AIza~1111:gemini-2.5-pro", s.PayloadField);
        Assert.Equal("stt:AIza~1111", d.TicksField);
        Assert.Equal("st:AIza~1111", d.PayloadField);
    }

    [Fact]
    public void FormatComparableTicks_preserves_exact_64bit_ordering_without_lua_double_truncation()
    {
        var t1 = Start.UtcTicks;
        var t2 = t1 + 1; // 1 tick difference would be lost in Lua 5.1 IEEE 754 double!

        var s1 = RedisKeyPoolCoordinator.FormatComparableTicks(t1);
        var s2 = RedisKeyPoolCoordinator.FormatComparableTicks(t2);

        Assert.Equal(20, s1.Length);
        Assert.Equal(20, s2.Length);
        Assert.True(string.CompareOrdinal(s2, s1) > 0);
    }

    [Fact]
    public void Stale_cooldown_replayed_after_a_later_Reinstate_is_rejected_by_CRDT_epoch_barrier()
    {
        var bus = new OutOfOrderReplayBus();
        var time = new FakeTimeProvider(Start);

        using var pool = BuildPod("prod", bus, time);
        var keyId = pool.Inspect()[0].KeyId;

        // Remote cooldown authored at t=0 until t+6h.
        var oldCooldown = new KeyPoolMutation
        {
            PoolName = "prod",
            KeyId = keyId,
            Kind = KeyMutationKind.Cooldown,
            TimestampTicks = Start.UtcTicks,
            CooldownUntilTicks = Start.AddHours(6).UtcTicks,
            QuotaClass = QuotaClass.RequestsPerDay,
            OriginNodeId = "pod-remote",
        };
        bus.Deliver(oldCooldown);
        Assert.Equal(KeyStatus.Cooling, pool.Inspect()[0].Status);

        // Operator reinstates at t+10s.
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(pool.Reinstate(keyId));
        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);

        // Stale anti-entropy replays the older cooldown from t=0 -> MUST be ignored!
        bus.Deliver(oldCooldown);
        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);
    }

    [Fact]
    public void Source_generated_json_round_trips_KeyPoolMutation_without_reflection()
    {
        var mutation = new KeyPoolMutation
        {
            PoolName = "openai",
            KeyId = "sk-1~abcd1234",
            Kind = KeyMutationKind.Cooldown,
            TimestampTicks = Start.UtcTicks,
            CooldownUntilTicks = Start.AddMinutes(30).UtcTicks,
            Scope = "gpt-4o",
            QuotaClass = QuotaClass.TokensPerMinute,
            Reason = "openai: TPM via provider hint",
            OriginNodeId = "pod-a",
        };

        var json = JsonSerializer.Serialize(mutation, RedisCoordinatorJsonContext.Default.KeyPoolMutation);
        var restored = JsonSerializer.Deserialize(json, RedisCoordinatorJsonContext.Default.KeyPoolMutation);

        Assert.Equal(mutation, restored);
    }

    [Fact]
    public async Task Two_pods_converge_via_CRDT_cooldown_and_LWW_disable_reinstate_and_group_propagation()
    {
        var cluster = new InMemoryClusterBus();
        var time = new FakeTimeProvider(Start);

        using var podA = BuildPod("prod", cluster, time);
        using var podB = BuildPod("prod", cluster, time);

        // Pod A hits 429 RPD on project-a key 1 -> Pod B immediately cools BOTH project-a keys!
        await using (var lease = await podA.RentAsync())
        {
            Assert.Equal("proj-a", lease.Key.QuotaGroup);
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(8), QuotaClass.RequestsPerDay, "rpd"));
        }

        // Pod B must immediately route straight to proj-b without hitting proj-a at all.
        await using (var leaseB = await podB.RentAsync())
        {
            Assert.Equal("proj-b", leaseB.Key.QuotaGroup);
        }

        // Pod A disables proj-b key; Pod B receives it immediately.
        var projBId = podA.Inspect().Single(s => s.Status == KeyStatus.Available).KeyId;
        Assert.True(podA.Disable(projBId, "revoked"));
        Assert.Equal(KeyStatus.Disabled, podB.Inspect().Single(s => s.KeyId == projBId).Status);

        // Pod B reinstates proj-b key at a later timestamp; Pod A converges to Available (LWW).
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(podB.Reinstate(projBId));
        Assert.Equal(KeyStatus.Available, podA.Inspect().Single(s => s.KeyId == projBId).Status);

        // A freshly started Pod C reconciles via FetchAllAsync on first rent.
        using var podC = BuildPod("prod", cluster, time);
        await using var leaseC = await podC.RentAsync();
        Assert.Equal(projBId, leaseC.Key.Id);
    }

    [Fact]
    public async Task Failing_coordinator_fails_open_without_breaking_local_rents()
    {
        var broken = new ThrowingCoordinator();
        var options = new KeyPoolOptions
        {
            TimeProvider = new FakeTimeProvider(Start),
            FailurePolicy = KeyFailurePolicies.Generic,
        };
        options.AddKey("sk-local-fallback-0000000000");
        options.CoordinateWith(broken);

        using var pool = new KeyPool("fail-open", options);

        await using var lease = await pool.RentAsync();
        lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(1), QuotaClass.RequestsPerMinute, "rpm"));
        Assert.Equal(KeyStatus.Cooling, pool.Inspect()[0].Status);
    }

    private static KeyPool BuildPod(string name, IKeyPoolCoordinator coordinator, FakeTimeProvider time)
    {
        var options = new KeyPoolOptions
        {
            TimeProvider = time,
            FailurePolicy = KeyFailurePolicies.Generic,
        };

        options.AddKey(new ApiKey("proj-a-key-1-0000000000000") { QuotaGroup = "proj-a" });
        options.AddKey(new ApiKey("proj-a-key-2-0000000000000") { QuotaGroup = "proj-a" });
        options.AddKey(new ApiKey("proj-b-key-1-0000000000000") { QuotaGroup = "proj-b" });
        options.CoordinateWith(coordinator);
        return new KeyPool(name, options);
    }

    private sealed class InMemoryClusterBus : IKeyPoolCoordinator
    {
        private readonly ConcurrentDictionary<string, KeyPoolMutation> _state = new(StringComparer.Ordinal);
        private readonly List<(string Pool, Action<KeyPoolMutation> Handler)> _subs = [];
        private readonly object _lock = new();

        public ValueTask PublishAsync(KeyPoolMutation mutation, CancellationToken cancellationToken = default)
        {
            var (_, payloadField, incomingTicks) = RedisKeyPoolCoordinator.ResolveFields(mutation);
            var key = $"{mutation.PoolName}:{payloadField}";

            var updated = false;
            lock (_lock)
            {
                if (!_state.TryGetValue(key, out var existing) ||
                    incomingTicks >= RedisKeyPoolCoordinator.ResolveFields(existing).RegisterTicks)
                {
                    _state[key] = mutation;
                    updated = true;
                }
            }

            if (updated)
            {
                Action<KeyPoolMutation>[] targets;
                lock (_lock)
                {
                    targets = _subs
                        .Where(s => string.Equals(s.Pool, mutation.PoolName, StringComparison.Ordinal))
                        .Select(s => s.Handler)
                        .ToArray();
                }

                foreach (var target in targets)
                {
                    target(mutation);
                }
            }

            return ValueTask.CompletedTask;
        }

        public IDisposable Subscribe(string poolName, Action<KeyPoolMutation> onRemoteMutation)
        {
            var entry = (poolName, onRemoteMutation);
            lock (_lock)
            {
                _subs.Add(entry);
            }

            return new Unsub(() =>
            {
                lock (_lock)
                {
                    _subs.Remove(entry);
                }
            });
        }

        public ValueTask<IReadOnlyList<KeyPoolMutation>> FetchAllAsync(string poolName, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<KeyPoolMutation> snapshot = _state.Values
                .Where(m => string.Equals(m.PoolName, poolName, StringComparison.Ordinal))
                .ToArray();
            return ValueTask.FromResult(snapshot);
        }

        private sealed class Unsub(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class ThrowingCoordinator : IKeyPoolCoordinator
    {
        public ValueTask PublishAsync(KeyPoolMutation mutation, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("redis down");

        public IDisposable Subscribe(string poolName, Action<KeyPoolMutation> onRemoteMutation) =>
            new NoopDisposable();

        public ValueTask<IReadOnlyList<KeyPoolMutation>> FetchAllAsync(string poolName, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("redis down");

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class OutOfOrderReplayBus : IKeyPoolCoordinator
    {
        private Action<KeyPoolMutation>? _handler;

        public void Deliver(KeyPoolMutation mutation) => _handler?.Invoke(mutation);

        public ValueTask PublishAsync(KeyPoolMutation mutation, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public IDisposable Subscribe(string poolName, Action<KeyPoolMutation> onRemoteMutation)
        {
            _handler = onRemoteMutation;
            return new Noop();
        }

        public ValueTask<IReadOnlyList<KeyPoolMutation>> FetchAllAsync(string poolName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<KeyPoolMutation>>([]);

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }
}
