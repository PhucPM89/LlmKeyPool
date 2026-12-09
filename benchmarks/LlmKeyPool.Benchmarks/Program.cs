using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using LlmKeyPool;
using LlmKeyPool.Selection;

BenchmarkSwitcher.FromAssembly(typeof(KeyPoolHotPathBenchmarks).Assembly).Run(args);

[MemoryDiagnoser]
public class KeyPoolHotPathBenchmarks
{
    private KeyPool _roundRobin = null!;
    private KeyPool _leastLoaded = null!;
    private KeyPool _boundedAffinity = null!;
    private KeyPool _adaptive = null!;
    private readonly RentOptions _affinityOptions = new() { AffinityKey = "conv:agent-session-42" };

    [Params(5, 50)]
    public int KeyCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _roundRobin = CreatePool(KeyCount, KeySelectors.RoundRobin);
        _leastLoaded = CreatePool(KeyCount, KeySelectors.LeastLoaded);
        _boundedAffinity = CreatePool(KeyCount, KeySelectors.BoundedAffinity());
        _adaptive = CreatePool(KeyCount, KeySelectors.Adaptive);

        // Warm initial load gate once (matches steady-state production behavior).
        Warm(_roundRobin);
        Warm(_leastLoaded);
        Warm(_boundedAffinity);
        Warm(_adaptive);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _roundRobin.Dispose();
        _leastLoaded.Dispose();
        _boundedAffinity.Dispose();
        _adaptive.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async ValueTask RoundRobin_RentAndRelease()
    {
        await using var lease = await _roundRobin.RentAsync();
    }

    [Benchmark]
    public async ValueTask LeastLoaded_RentAndRelease()
    {
        await using var lease = await _leastLoaded.RentAsync();
    }

    [Benchmark]
    public async ValueTask BoundedAffinity_RentAndRelease()
    {
        await using var lease = await _boundedAffinity.RentAsync(_affinityOptions);
    }

    [Benchmark]
    public async ValueTask AdaptiveP2C_RentAndRelease()
    {
        await using var lease = await _adaptive.RentAsync();
    }

    private static KeyPool CreatePool(int count, IKeySelector selector)
    {
        var options = new KeyPoolOptions
        {
            Selector = selector,
            MaxConcurrencyPerKey = 16,
        };

        for (var i = 0; i < count; i++)
        {
            options.AddKey($"sk-bench-key-{i:D4}-0000000000000000");
        }

        return new KeyPool($"bench-{count}", options);
    }

    private static void Warm(KeyPool pool)
    {
        var lease = pool.RentAsync().AsTask().GetAwaiter().GetResult();
        lease.ReportSuccess(128);
        lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
