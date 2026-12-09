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

    /// <summary>
    /// Rotates through keys in proportion to <see cref="ApiKey.Weight"/>. A key with weight 3
    /// receives three times as many primary picks as a key with weight 1.
    /// </summary>
    public static IKeySelector WeightedRoundRobin { get; } = new WeightedRoundRobinSelector();

    /// <summary>
    /// Consistently maps <see cref="RentOptions.AffinityKey"/> using Rendezvous Hashing (HRW),
    /// keeping sessions pinned to the same credential for prompt-cache locality while moving only
    /// ~1/N of traffic when a key cools down. Falls back to <see cref="RoundRobin"/> when no
    /// affinity key is supplied.
    /// </summary>
    public static IKeySelector Affinity { get; } = new AffinitySelector(loadFactor: null);

    /// <summary>
    /// Bounded-Load Rendezvous Hashing (HRW): preserves prompt-cache locality like
    /// <see cref="Affinity"/> while capping any single key at
    /// <c>ceil(loadFactor * averageInFlight)</c> so a bursty tenant or sub-agent swarm spills
    /// cleanly onto the next HRW candidate instead of overloading one key.
    /// </summary>
    /// <param name="loadFactor">
    /// Multiplier over mean in-flight load (must be at least <c>1.0</c>). Defaults to <c>1.25</c>.
    /// </param>
    public static IKeySelector BoundedAffinity(double loadFactor = 1.25) =>
        loadFactor >= 1.0 && !double.IsNaN(loadFactor) && !double.IsInfinity(loadFactor)
            ? new AffinitySelector(loadFactor)
            : throw new ArgumentOutOfRangeException(nameof(loadFactor), loadFactor, "Load factor must be at least 1.0.");

    /// <summary>
    /// Prefers the key reporting the highest remaining rate-limit headroom from proactive
    /// response headers, breaking ties by lowest in-flight load and least recently used.
    /// </summary>
    public static IKeySelector MostHeadroom { get; } = new MostHeadroomSelector();

    /// <summary>
    /// Adaptive Power-of-Two-Choices (P2C) selector combining in-flight concurrency, EWMA latency,
    /// and proactive rate-limit headroom to steer away from silently throttled keys without
    /// stampeding a single winner.
    /// </summary>
    public static IKeySelector Adaptive { get; } = new AdaptiveP2CSelector();

    private sealed class RoundRobinSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            if (candidates.Count <= 1)
            {
                return candidates;
            }

            var start = (int)(((context.Cursor % candidates.Count) + candidates.Count) % candidates.Count);
            return start == 0 ? candidates : new RotatedListView(candidates, start);
        }
    }

    private sealed class LeastRecentlyUsedSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            var count = candidates.Count;
            if (count <= 1)
            {
                return candidates;
            }

            // Snapshot mutable timestamps before sorting so concurrent updates cannot violate
            // comparator transitivity and cause Array.Sort to throw.
            var snapshot = new (KeyEntry Entry, long Ticks)[count];
            for (var i = 0; i < count; i++)
            {
                var entry = candidates[i];
                snapshot[i] = (entry, entry.LastUsedAt?.UtcTicks ?? 0);
            }

            Array.Sort(snapshot, static (a, b) => a.Ticks.CompareTo(b.Ticks));

            var ordered = new KeyEntry[count];
            for (var i = 0; i < count; i++)
            {
                ordered[i] = snapshot[i].Entry;
            }

            return ordered;
        }
    }

    private sealed class LeastLoadedSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            var count = candidates.Count;
            if (count <= 1)
            {
                return candidates;
            }

            var snapshot = new (KeyEntry Entry, int InFlight, long Ticks)[count];
            for (var i = 0; i < count; i++)
            {
                var entry = candidates[i];
                snapshot[i] = (entry, entry.InFlight, entry.LastUsedAt?.UtcTicks ?? 0);
            }

            Array.Sort(snapshot, static (a, b) =>
            {
                var byLoad = a.InFlight.CompareTo(b.InFlight);
                return byLoad != 0 ? byLoad : a.Ticks.CompareTo(b.Ticks);
            });

            var ordered = new KeyEntry[count];
            for (var i = 0; i < count; i++)
            {
                ordered[i] = snapshot[i].Entry;
            }

            return ordered;
        }
    }

    private sealed class WeightedRoundRobinSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            if (candidates.Count <= 1)
            {
                return candidates;
            }

            long totalWeight = 0;
            for (var i = 0; i < candidates.Count; i++)
            {
                totalWeight += candidates[i].Key.Weight;
            }

            var slot = ((context.Cursor % totalWeight) + totalWeight) % totalWeight;
            var start = 0;
            long cumulative = 0;
            for (var i = 0; i < candidates.Count; i++)
            {
                cumulative += candidates[i].Key.Weight;
                if (slot < cumulative)
                {
                    start = i;
                    break;
                }
            }

            return start == 0 ? candidates : new RotatedListView(candidates, start);
        }
    }

    private sealed class AffinitySelector(double? loadFactor) : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            var count = candidates.Count;
            if (count <= 1)
            {
                return candidates;
            }

            if (string.IsNullOrWhiteSpace(context.AffinityKey))
            {
                return RoundRobin.Order(candidates, in context);
            }

            // Rendezvous Hashing (Highest Random Weight): removing one cooling key only remaps
            // affinity keys that landed on that key, preserving prompt-cache locality for the rest.
            var scored = new (KeyEntry Entry, ulong Score, int InFlight)[count];
            var totalInFlight = 0;
            for (var i = 0; i < count; i++)
            {
                var entry = candidates[i];
                var inFlight = entry.InFlight;
                totalInFlight += inFlight;
                scored[i] = (entry, RendezvousScore(context.AffinityKey, entry.Key.Id), inFlight);
            }

            Array.Sort(scored, static (a, b) =>
            {
                var byScore = b.Score.CompareTo(a.Score);
                return byScore != 0
                    ? byScore
                    : string.CompareOrdinal(a.Entry.Key.Id, b.Entry.Key.Id);
            });

            var ordered = new KeyEntry[count];
            if (loadFactor is { } factor)
            {
                // Consistent Hashing with Bounded Loads: prefer HRW order among keys below the
                // dynamic load ceiling, spilling hot-tenant bursts onto the next HRW candidate.
                var cap = Math.Max(1, (int)Math.Ceiling(factor * (totalInFlight + 1) / count));
                var write = 0;
                for (var i = 0; i < count; i++)
                {
                    if (scored[i].InFlight < cap)
                    {
                        ordered[write++] = scored[i].Entry;
                    }
                }

                for (var i = 0; i < count; i++)
                {
                    if (scored[i].InFlight >= cap)
                    {
                        ordered[write++] = scored[i].Entry;
                    }
                }

                return ordered;
            }

            for (var i = 0; i < count; i++)
            {
                ordered[i] = scored[i].Entry;
            }

            return ordered;
        }

        // 64-bit FNV-1a followed by a SplitMix64 finalizer for uniform avalanche across short ids.
        private static ulong RendezvousScore(string affinityKey, string keyId)
        {
            const ulong offsetBasis = 14695981039346656037ul;
            const ulong prime = 1099511628211ul;

            var hash = offsetBasis;
            foreach (var ch in affinityKey)
            {
                hash ^= ch;
                hash *= prime;
            }

            hash ^= 0xfful;
            hash *= prime;

            foreach (var ch in keyId)
            {
                hash ^= ch;
                hash *= prime;
            }

            // SplitMix64 avalanche
            hash ^= hash >> 30;
            hash *= 0xbf58476d1ce4e5b9ul;
            hash ^= hash >> 27;
            hash *= 0x94d049bb133111ebul;
            hash ^= hash >> 31;
            return hash;
        }
    }

    private sealed class MostHeadroomSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            var count = candidates.Count;
            if (count <= 1)
            {
                return candidates;
            }

            var snapshot = new (KeyEntry Entry, double Headroom, int InFlight, long Ticks)[count];
            for (var i = 0; i < count; i++)
            {
                var entry = candidates[i];
                var headroom = entry.LastRateLimit?.HeadroomRatioAt(context.Now) ?? 1.0;
                snapshot[i] = (entry, headroom, entry.InFlight, entry.LastUsedAt?.UtcTicks ?? 0);
            }

            Array.Sort(snapshot, static (a, b) =>
            {
                var byHeadroom = b.Headroom.CompareTo(a.Headroom);
                if (byHeadroom != 0)
                {
                    return byHeadroom;
                }

                var byLoad = a.InFlight.CompareTo(b.InFlight);
                return byLoad != 0 ? byLoad : a.Ticks.CompareTo(b.Ticks);
            });

            var ordered = new KeyEntry[count];
            for (var i = 0; i < count; i++)
            {
                ordered[i] = snapshot[i].Entry;
            }

            return ordered;
        }
    }

    private sealed class AdaptiveP2CSelector : IKeySelector
    {
        public IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context)
        {
            var count = candidates.Count;
            if (count <= 1)
            {
                return candidates;
            }

            double latencySum = 0;
            var latencySamples = 0;

            for (var i = 0; i < count; i++)
            {
                if (candidates[i].AverageLatencyAt(context.Now) is { } ms)
                {
                    latencySum += ms;
                    latencySamples++;
                }
            }

            var baselineLatency = latencySamples > 0 ? Math.Max(1.0, latencySum / latencySamples) : 100.0;
            var scored = new (KeyEntry Entry, double Cost)[count];

            for (var i = 0; i < count; i++)
            {
                var entry = candidates[i];
                var latency = Math.Max(1.0, entry.AverageLatencyAt(context.Now, baselineLatency) ?? baselineLatency);
                var headroom = Math.Max(0.05, entry.LastRateLimit?.HeadroomRatioAt(context.Now) ?? 1.0);
                var cost = (1.0 + entry.InFlight) * latency / headroom;
                scored[i] = (entry, cost);
            }

            // Pick the primary via Power-of-Two-Choices to avoid herd-herding onto a single
            // lowest-cost key under burst concurrency, then fall back in ascending cost order.
            var firstIndex = Random.Shared.Next(count);
            var secondIndex = Random.Shared.Next(count - 1);
            if (secondIndex >= firstIndex)
            {
                secondIndex++;
            }

            var winnerIndex = scored[firstIndex].Cost <= scored[secondIndex].Cost ? firstIndex : secondIndex;
            var winner = scored[winnerIndex].Entry;

            Array.Sort(scored, static (a, b) => a.Cost.CompareTo(b.Cost));

            var ordered = new KeyEntry[count];
            ordered[0] = winner;
            var write = 1;
            for (var i = 0; i < count; i++)
            {
                if (!ReferenceEquals(scored[i].Entry, winner))
                {
                    ordered[write++] = scored[i].Entry;
                }
            }

            return ordered;
        }
    }

    private sealed class RotatedListView(IReadOnlyList<KeyEntry> source, int start) : IReadOnlyList<KeyEntry>
    {
        public int Count => source.Count;

        public KeyEntry this[int index] => source[(start + index) % source.Count];

        public IEnumerator<KeyEntry> GetEnumerator()
        {
            for (var i = 0; i < source.Count; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
