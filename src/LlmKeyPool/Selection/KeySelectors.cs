namespace LlmKeyPool.Selection;

/// <summary>
/// Built-in <see cref="IKeySelector"/> strategies.
/// </summary>
public static class KeySelectors
{
    /// <summary>
    /// Even rotation through the pool. The default.
    /// </summary>
    /// <remarks>
    /// The cursor is reserved by the pool at rent time rather than advanced on completion.
    /// Advancing on completion lets concurrent callers all read the same cursor before any
    /// response arrives, so they stampede the pool in identical order instead of spreading out.
    /// </remarks>
    public static IKeySelector RoundRobin { get; } = new RoundRobinSelector();

    /// <summary>
    /// Prefers the key untouched for longest. Maximises the gap between hits on any one key,
    /// which suits request-per-minute limits better than plain rotation does.
    /// </summary>
    public static IKeySelector LeastRecentlyUsed { get; } = new LeastRecentlyUsedSelector();

    /// <summary>
    /// Prefers the key with the fewest in-flight requests, breaking ties by least recently used.
    /// </summary>
    public static IKeySelector LeastLoaded { get; } = new LeastLoadedSelector();

    private sealed class RoundRobinSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            if (candidates.Count <= 1)
            {
                return candidates;
            }

            var start = (int)(((context.Cursor % candidates.Count) + candidates.Count) % candidates.Count);
            var ordered = new KeyEntry[candidates.Count];
            for (var i = 0; i < candidates.Count; i++)
            {
                ordered[i] = candidates[(start + i) % candidates.Count];
            }

            return ordered;
        }
    }

    private sealed class LeastRecentlyUsedSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            if (candidates.Count <= 1)
            {
                return candidates;
            }

            var ordered = candidates.ToArray();
            Array.Sort(ordered, static (a, b) => Ticks(a).CompareTo(Ticks(b)));
            return ordered;
        }

        private static long Ticks(KeyEntry entry) => entry.LastUsedAt?.UtcTicks ?? 0;
    }

    private sealed class LeastLoadedSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            if (candidates.Count <= 1)
            {
                return candidates;
            }

            var ordered = candidates.ToArray();
            Array.Sort(ordered, static (a, b) =>
            {
                var byLoad = a.InFlight.CompareTo(b.InFlight);
                return byLoad != 0
                    ? byLoad
                    : (a.LastUsedAt?.UtcTicks ?? 0).CompareTo(b.LastUsedAt?.UtcTicks ?? 0);
            });

            return ordered;
        }
    }
}
