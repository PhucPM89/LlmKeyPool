using System.Diagnostics;
using System.Diagnostics.Metrics;
using LlmKeyPool.Diagnostics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace LlmKeyPool.Tests;

public class KeyPoolDiagnosticsTests
{
    [Fact]
    public async Task Rents_are_counted_and_their_wait_recorded()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);
        using var rents = Collect<long>(pool, KeyPoolTelemetry.RentCount);
        using var waits = Collect<double>(pool, KeyPoolTelemetry.RentWait);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportSuccess();
        }

        Assert.Equal(1, rents.GetMeasurementSnapshot().EvaluateAsCounter());
        Assert.Single(waits.GetMeasurementSnapshot());
        Assert.Equal("test", rents.LastMeasurement!.Tags["pool"]);
    }

    [Fact]
    public async Task A_cooldown_is_counted_and_tagged_with_its_quota_class()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);
        using var cooldowns = Collect<long>(pool, KeyPoolTelemetry.Cooldowns);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportFailure(429, message: "Quota exceeded: requests per day (RPD)");
        }

        var measurement = Assert.Single(cooldowns.GetMeasurementSnapshot());
        Assert.Equal(1, measurement.Value);
        Assert.Equal(nameof(QuotaClass.RequestsPerDay), measurement.Tags["quota_class"]);
    }

    [Fact]
    public async Task A_disabled_key_is_counted_separately_from_a_cooldown()
    {
        var (pool, _) = TestPool.Create(keyCount: 2);
        using var cooldowns = Collect<long>(pool, KeyPoolTelemetry.Cooldowns);
        using var disables = Collect<long>(pool, KeyPoolTelemetry.Disables);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportFailure(401, message: "invalid credential");
        }

        Assert.Empty(cooldowns.GetMeasurementSnapshot());
        Assert.Equal(1, disables.GetMeasurementSnapshot().EvaluateAsCounter());
    }

    [Fact]
    public async Task Available_keys_are_observable_as_a_gauge()
    {
        var (pool, _) = TestPool.Create(keyCount: 3);
        using var available = Collect<int>(pool, KeyPoolTelemetry.KeysAvailable);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(30), QuotaClass.RequestsPerMinute, "test"));
        }

        available.RecordObservableInstruments();

        Assert.Equal(2, available.LastMeasurement!.Value);
    }

    [Fact]
    public async Task A_rent_that_finds_nothing_is_counted()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);
        using var failures = Collect<long>(pool, KeyPoolTelemetry.RentFailures);

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(4), QuotaClass.RequestsPerDay, "test"));
        }

        await Assert.ThrowsAsync<NoKeyAvailableException>(async () => await pool.RentAsync());

        var measurement = Assert.Single(failures.GetMeasurementSnapshot());
        Assert.Equal(1, measurement.Value);
        Assert.Equal("all_cooling", measurement.Tags["reason"]);
    }

    [Fact]
    public async Task A_rent_produces_a_span_carrying_the_key_id()
    {
        // The activity source is process-wide, so this pool gets a unique name and the recorded
        // spans are filtered by it. Otherwise parallel test classes leak into the assertion.
        var poolName = $"span-{Guid.NewGuid():N}";
        var (pool, _) = TestPool.Create(keyCount: 1, name: poolName);

        var recorded = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == KeyPoolTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("llmkeypool.pool"), poolName))
                {
                    lock (recorded)
                    {
                        recorded.Add(activity);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        string keyId;
        await using (var lease = await pool.RentAsync())
        {
            keyId = lease.Key.Id;
            lease.ReportSuccess();
        }

        var activity = Assert.Single(recorded);
        Assert.Equal("LlmKeyPool.Rent", activity.OperationName);
        Assert.Equal(keyId, activity.GetTagItem("llmkeypool.key.id"));
        Assert.Equal(poolName, activity.GetTagItem("llmkeypool.pool"));
    }

    // Each pool scopes its meter to itself, so a collector targets exactly one pool and is not
    // polluted by other test classes running in parallel.
    private static MetricCollector<T> Collect<T>(KeyPool pool, string instrument)
        where T : struct
        => new(pool, KeyPoolTelemetry.Name, instrument);
}
