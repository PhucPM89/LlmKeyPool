using System.Text.Json;
using LlmKeyPool.Policies;
using LlmKeyPool.Storage;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Tests;

public class KeyPoolStateTests
{
    private const string KeyOne = "test-key-1-xxxxxxxxxxxxxxxxxxxxxxxx";
    private const string KeyTwo = "test-key-2-xxxxxxxxxxxxxxxxxxxxxxxx";

    [Fact]
    public async Task A_snapshot_carries_no_secret_material()
    {
        var pool = BuildPool(new InMemoryKeyStateStore(), new FakeTimeProvider(TestPool.Start));

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(6), QuotaClass.TokensPerDay, "daily quota"));
        }

        var json = JsonSerializer.Serialize(pool.ExportState());

        foreach (var state in pool.Inspect())
        {
            Assert.Contains(state.KeyId, json, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(KeyOne, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyTwo, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_day_long_cooldown_survives_a_restart()
    {
        var store = new InMemoryKeyStateStore();
        var time = new FakeTimeProvider(TestPool.Start);

        var first = BuildPool(store, time);
        await using (var lease = await first.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(8), QuotaClass.RequestsPerDay, "daily quota"));
        }

        await first.SaveStateAsync();

        // A fresh process, same keys, same store.
        var second = BuildPool(store, time);
        await using var lease2 = await second.RentAsync();

        var restored = second.Inspect().Single(state => state.Status == KeyStatus.Cooling);
        Assert.Equal(TestPool.Start.AddHours(8), restored.CooldownUntil);
        Assert.NotEqual(restored.KeyId, lease2.Key.Id);
    }

    [Fact]
    public async Task Importing_a_snapshot_never_shortens_a_cooldown_this_process_recorded()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(12), QuotaClass.TokensPerDay, "daily quota"));
        }

        var stale = pool.ExportState();
        var shortened = new KeyPoolSnapshot
        {
            PoolName = stale.PoolName,
            UpdatedAt = stale.UpdatedAt,
            Cursor = stale.Cursor,
            Keys = [.. stale.Keys.Select(key => new PersistedKeyState
            {
                KeyId = key.KeyId,
                CooldownUntilTicks = TestPool.Start.AddMinutes(1).UtcTicks,
            })],
        };

        pool.ImportState(shortened);

        Assert.Equal(TestPool.Start.AddHours(12), pool.Inspect()[0].CooldownUntil);
    }

    [Fact]
    public void An_unknown_key_in_a_snapshot_is_ignored()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        pool.ImportState(new KeyPoolSnapshot
        {
            PoolName = "test",
            Keys = [new PersistedKeyState
            {
                KeyId = "AIza~deadbeef",
                CooldownUntilTicks = TestPool.Start.AddHours(20).UtcTicks,
            }],
        });

        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);
    }

    [Fact]
    public void A_snapshot_from_a_newer_schema_is_ignored_rather_than_misread()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);
        var keyId = pool.Inspect()[0].KeyId;

        pool.ImportState(new KeyPoolSnapshot
        {
            SchemaVersion = KeyPoolSnapshot.CurrentSchemaVersion + 1,
            PoolName = "test",
            Keys = [new PersistedKeyState { KeyId = keyId, Disabled = true }],
        });

        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);
    }

    [Fact]
    public async Task AutoSave_writes_health_back_to_the_store()
    {
        var store = new InMemoryKeyStateStore();
        var (pool, _) = TestPool.Create(keyCount: 1, options => options.PersistTo(store));

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(3), QuotaClass.RequestsPerDay, "daily quota"));
        }

        // AutoSave is fire-and-forget, so give the write a bounded chance to land.
        KeyPoolSnapshot? saved = null;
        for (var i = 0; i < 50 && saved is null; i++)
        {
            saved = await store.LoadAsync("test");
            if (saved is null)
            {
                await Task.Yield();
            }
        }

        Assert.NotNull(saved);
        Assert.Equal(TestPool.Start.AddHours(3).UtcTicks, saved.Keys[0].CooldownUntilTicks);
    }

    [Fact]
    public async Task Reinstate_returns_a_disabled_key_to_service()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Disable("rotated out by mistake"));
        }

        Assert.Equal(KeyStatus.Disabled, pool.Inspect()[0].Status);
        Assert.True(pool.Reinstate(pool.Inspect()[0].KeyId));
        Assert.Equal(KeyStatus.Available, pool.Inspect()[0].Status);
        Assert.False(pool.Reinstate("not-a-key"));
    }

    private static KeyPool BuildPool(IKeyStateStore store, TimeProvider time)
    {
        var options = new KeyPoolOptions
        {
            TimeProvider = time,
            StateStore = store,
            FailurePolicy = KeyFailurePolicies.Generic,
        };

        options.AddKeys($"{KeyOne},{KeyTwo}");
        return new KeyPool("test", options);
    }
}
