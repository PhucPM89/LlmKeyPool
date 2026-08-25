using LlmKeyPool.Policies;
using LlmKeyPool.Storage;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Tests;

public class FileKeyStateStoreTests : IDisposable
{
    private const string KeyOne = "file-key-one-000000000000";
    private const string KeyTwo = "file-key-two-000000000000";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "llmkeypool-tests", Guid.NewGuid().ToString("N"));

    private string Path_ => Path.Combine(_directory, "keys.json");

    [Fact]
    public async Task Loading_a_missing_file_yields_nothing()
    {
        Assert.Null(await new FileKeyStateStore(Path_).LoadAsync("test"));
    }

    [Fact]
    public async Task A_cooldown_survives_a_restart()
    {
        var time = new FakeTimeProvider(TestPool.Start);

        using (var first = BuildPool(time))
        {
            await using var lease = await first.RentAsync();
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(9), QuotaClass.TokensPerDay, "daily quota"));
            await first.SaveStateAsync();
        }

        using var second = BuildPool(time);
        await using var _ = await second.RentAsync();

        var restored = second.Inspect().Single(state => state.Status == KeyStatus.Cooling);
        Assert.Equal(TestPool.Start.AddHours(9), restored.CooldownUntil);
        Assert.Equal(QuotaClass.TokensPerDay, restored.LastQuotaClass);
    }

    [Fact]
    public async Task The_file_contains_no_key_material()
    {
        using var pool = BuildPool(new FakeTimeProvider(TestPool.Start));
        await using (var lease = await pool.RentAsync())
        {
            lease.ReportSuccess(512);
        }

        await pool.SaveStateAsync();
        var json = await File.ReadAllTextAsync(Path_);

        Assert.DoesNotContain(KeyOne, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyTwo, json, StringComparison.Ordinal);
        Assert.Contains(ApiKey.Fingerprint(KeyOne), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_snapshot_written_by_another_pool_is_ignored()
    {
        var store = new FileKeyStateStore(Path_);
        await store.SaveAsync(new KeyPoolSnapshot
        {
            PoolName = "some-other-pool",
            Keys = [new PersistedKeyState { KeyId = ApiKey.Fingerprint(KeyOne), Disabled = true }],
        });

        Assert.Null(await store.LoadAsync("test"));
    }

    [Fact]
    public async Task A_partial_write_cannot_destroy_the_previous_snapshot()
    {
        var store = new FileKeyStateStore(Path_);
        await store.SaveAsync(Snapshot(cursor: 1));
        await store.SaveAsync(Snapshot(cursor: 2));

        // Writes land on a temporary file and are then moved into place, so no leftovers remain.
        Assert.False(File.Exists(Path_ + ".tmp"));
        Assert.Equal(2, (await store.LoadAsync("test"))!.Cursor);
    }

    [Fact]
    public async Task Concurrent_saves_do_not_corrupt_the_file()
    {
        var store = new FileKeyStateStore(Path_);

        await Task.WhenAll(Enumerable
            .Range(0, 20)
            .Select(i => store.SaveAsync(Snapshot(cursor: i)).AsTask()));

        var loaded = await store.LoadAsync("test");
        Assert.NotNull(loaded);
        Assert.InRange(loaded.Cursor, 0, 19);
    }

    [Fact]
    public async Task The_directory_is_created_if_it_does_not_exist()
    {
        var nested = Path.Combine(_directory, "a", "b", "keys.json");
        await new FileKeyStateStore(nested).SaveAsync(Snapshot(cursor: 0));

        Assert.True(File.Exists(nested));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static KeyPoolSnapshot Snapshot(long cursor) => new()
    {
        PoolName = "test",
        Cursor = cursor,
        UpdatedAt = TestPool.Start,
        Keys = [new PersistedKeyState { KeyId = ApiKey.Fingerprint(KeyOne) }],
    };

    private KeyPool BuildPool(TimeProvider time)
    {
        var options = new KeyPoolOptions
        {
            TimeProvider = time,
            FailurePolicy = KeyFailurePolicies.Generic,
        };

        options.AddKeys($"{KeyOne},{KeyTwo}");
        options.PersistTo(new FileKeyStateStore(Path_));

        return new KeyPool("test", options);
    }
}
