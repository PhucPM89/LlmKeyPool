using LlmKeyPool.Policies;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Tests;

/// <summary>
/// Builds pools whose clock the test drives, so cooldowns of hours are asserted without waiting.
/// </summary>
internal static class TestPool
{
    internal static readonly DateTimeOffset Start = new(2026, 6, 15, 5, 0, 0, TimeSpan.Zero);

    internal static (KeyPool Pool, FakeTimeProvider Time) Create(
        int keyCount = 3,
        Action<KeyPoolOptions>? configure = null,
        string name = "test")
    {
        var time = new FakeTimeProvider(Start);
        var options = new KeyPoolOptions
        {
            TimeProvider = time,
            FailurePolicy = KeyFailurePolicies.Generic,
        };

        for (var i = 1; i <= keyCount; i++)
        {
            options.AddKey($"test-key-{i}-{new string('x', 24)}");
        }

        configure?.Invoke(options);

        return (new KeyPool(name, options), time);
    }

    internal static string IdOf(this KeyPool pool, int index) => pool.Inspect()[index].KeyId;

    /// <summary>A policy that returns the same verdict for every failure.</summary>
    internal sealed class FixedPolicy : IKeyFailurePolicy
    {
        private readonly KeyVerdict _verdict;

        internal FixedPolicy(KeyVerdict verdict) => _verdict = verdict;

        public KeyVerdict Classify(in KeyFailureContext context) => _verdict;
    }
}
