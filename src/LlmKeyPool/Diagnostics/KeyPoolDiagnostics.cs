using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LlmKeyPool.Diagnostics;

/// <summary>
/// Names of the meter, activity source and instruments this library emits, so dashboards and
/// OpenTelemetry registrations can refer to them without string-guessing.
/// </summary>
public static class KeyPoolTelemetry
{
    /// <summary>Meter and activity source name. Pass to <c>AddMeter</c> / <c>AddSource</c>.</summary>
    public const string Name = "LlmKeyPool";

    /// <summary>Keys handed out.</summary>
    public const string RentCount = "llmkeypool.rent.count";

    /// <summary>Time spent waiting for a key, in milliseconds.</summary>
    public const string RentWait = "llmkeypool.rent.wait";

    /// <summary>Rents that found nothing usable.</summary>
    public const string RentFailures = "llmkeypool.rent.failures";

    /// <summary>Cooldowns applied, tagged by quota class.</summary>
    public const string Cooldowns = "llmkeypool.key.cooldowns";

    /// <summary>Keys withdrawn as unusable.</summary>
    public const string Disables = "llmkeypool.key.disables";

    /// <summary>Keys currently available.</summary>
    public const string KeysAvailable = "llmkeypool.keys.available";

    /// <summary>Requests currently holding a key.</summary>
    public const string KeysInFlight = "llmkeypool.keys.inflight";
}

/// <summary>
/// Instruments for one pool.
/// </summary>
/// <remarks>
/// Key ids are deliberately absent from metric tags. A pool of 50 keys would otherwise produce
/// 50 time series per instrument, and the id is high-cardinality data that belongs in a trace
/// or in <see cref="IKeyPool.Inspect"/>, not in a counter.
/// </remarks>
internal sealed class KeyPoolDiagnostics : IDisposable
{
    private static readonly ActivitySource Source = new(KeyPoolTelemetry.Name);

    private readonly Meter _meter;
    private readonly Counter<long> _rents;
    private readonly Histogram<double> _rentWait;
    private readonly Counter<long> _rentFailures;
    private readonly Counter<long> _cooldowns;
    private readonly Counter<long> _disables;
    private readonly KeyValuePair<string, object?> _poolTag;

    /// <param name="poolName">Pool name, attached as a tag to every measurement.</param>
    /// <param name="scope">
    /// The owning pool. Used as the meter's scope so that two pools in one process produce
    /// separately addressable meters rather than one shared stream.
    /// </param>
    /// <param name="inspect">Reads current key health for the observable gauges.</param>
    internal KeyPoolDiagnostics(string poolName, object scope, Func<IReadOnlyList<KeyState>> inspect)
    {
        _poolTag = new KeyValuePair<string, object?>("pool", poolName);
        _meter = new Meter(KeyPoolTelemetry.Name, version: null, tags: null, scope: scope);

        _rents = _meter.CreateCounter<long>(KeyPoolTelemetry.RentCount, unit: "{rent}");
        _rentWait = _meter.CreateHistogram<double>(KeyPoolTelemetry.RentWait, unit: "ms");
        _rentFailures = _meter.CreateCounter<long>(KeyPoolTelemetry.RentFailures, unit: "{rent}");
        _cooldowns = _meter.CreateCounter<long>(KeyPoolTelemetry.Cooldowns, unit: "{key}");
        _disables = _meter.CreateCounter<long>(KeyPoolTelemetry.Disables, unit: "{key}");

        _meter.CreateObservableGauge(
            KeyPoolTelemetry.KeysAvailable,
            () => Observe(inspect, static state => state.Status == KeyStatus.Available ? 1 : 0),
            unit: "{key}");

        _meter.CreateObservableGauge(
            KeyPoolTelemetry.KeysInFlight,
            () => Observe(inspect, static state => state.InFlight),
            unit: "{request}");
    }

    internal Activity? StartRent(int attempt)
    {
        var activity = Source.StartActivity("LlmKeyPool.Rent", ActivityKind.Internal);
        activity?.SetTag("llmkeypool.pool", _poolTag.Value);
        activity?.SetTag("llmkeypool.attempt", attempt);
        return activity;
    }

    internal void RecordRent(string keyId, double waitMilliseconds)
    {
        _rents.Add(1, _poolTag);
        _rentWait.Record(waitMilliseconds, _poolTag);
        Activity.Current?.SetTag("llmkeypool.key.id", keyId);
    }

    internal void RecordRentFailure(string reason) =>
        _rentFailures.Add(1, _poolTag, new KeyValuePair<string, object?>("reason", reason));

    internal void RecordVerdict(KeyVerdict verdict)
    {
        if (verdict.Outcome == KeyOutcome.Unauthorized)
        {
            _disables.Add(1, _poolTag, new KeyValuePair<string, object?>("quota_class", verdict.QuotaClass.ToString()));
            return;
        }

        if (verdict.Cooldown > TimeSpan.Zero)
        {
            _cooldowns.Add(1, _poolTag, new KeyValuePair<string, object?>("quota_class", verdict.QuotaClass.ToString()));
        }
    }

    public void Dispose() => _meter.Dispose();

    private Measurement<int> Observe(Func<IReadOnlyList<KeyState>> inspect, Func<KeyState, int> project)
    {
        var total = 0;
        foreach (var state in inspect())
        {
            total += project(state);
        }

        return new Measurement<int>(total, _poolTag);
    }
}
