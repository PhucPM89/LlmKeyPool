using LlmKeyPool.Coordination;

namespace LlmKeyPool;

/// <summary>
/// The live health record for one key inside a pool. Selectors read it; only the pool writes it.
/// </summary>
public sealed class KeyEntry
{
    private const int ErrorSummaryLength = 300;
    private const double LatencyEwmaAlpha = 0.2;
    private static readonly TimeSpan LatencyDecayHalfLife = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LatencyStaleThreshold = TimeSpan.FromMinutes(10);

    // net8.0 has no System.Threading.Lock, so this stays a plain monitor object.
    private readonly object _sync = new();

    private ApiKey _key;
    private long _cooldownUntilTicks;
    private long _lastUsedTicks;
    private long _statusEpochTicks;
    private bool _disabled;
    private bool _retired;
    private int _gateDisposed;
    private bool _needsProbe;
    private int _probeInFlight;
    private bool _hasScopedCooldowns;
    private Dictionary<string, long>? _scopedCooldowns;
    private int _inFlight;
    private int _consecutiveFailures;
    private long _successCount;
    private long _failureCount;
    private long _tokensUsed;
    private long _minuteBucket = -1;
    private int _minuteRequests;
    private int _prevMinuteRequests;
    private long _minuteTokens;
    private long _prevMinuteTokens;
    private long _dayBucket = -1;
    private long _dayTokens;
    private bool _hasLatency;
    private double _ewmaLatencyMs;
    private long _lastLatencyTicks;
    private RateLimitFeedback? _lastRateLimit;
    private QuotaClass _lastQuotaClass = QuotaClass.None;
    private string? _lastErrorSummary;

    internal KeyEntry(ApiKey key, int maxConcurrency)
    {
        _key = key;
        MaxConcurrency = maxConcurrency;
        Gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    /// <summary>The credential this entry tracks.</summary>
    public ApiKey Key => Volatile.Read(ref _key);

    /// <summary>Effective concurrency cap for this key.</summary>
    public int MaxConcurrency { get; }

    /// <summary>Requests currently holding a slot on this key.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Whether the key has been permanently withdrawn.</summary>
    public bool IsDisabled => Volatile.Read(ref _disabled);

    /// <summary>
    /// Whether the key is awaiting a single half-open probe request after a long cooldown before
    /// returning to full concurrency.
    /// </summary>
    public bool IsProbing => Volatile.Read(ref _needsProbe);

    /// <summary>When the key becomes usable again, or <see langword="null"/> if it is not cooling.</summary>
    public DateTimeOffset? CooldownUntil
    {
        get
        {
            var ticks = Interlocked.Read(ref _cooldownUntilTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>When the key was last handed out.</summary>
    public DateTimeOffset? LastUsedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastUsedTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>Failures since the last success on this key.</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <summary>
    /// Exponentially weighted moving average of recent successful request latency (or TTFT when
    /// <see cref="IKeyLease.RecordFirstToken"/> is used) in milliseconds, or <see langword="null"/>
    /// if no sample has been recorded yet.
    /// </summary>
    public double? AverageLatencyMs
    {
        get
        {
            lock (_sync)
            {
                return _hasLatency ? _ewmaLatencyMs : null;
            }
        }
    }

    /// <summary>
    /// Returns the EWMA latency decayed toward <paramref name="neutralBaselineMs"/> based on how
    /// long ago the last sample was recorded, or <see langword="null"/> if no fresh sample exists.
    /// Prevents an old latency spike from permanently starving a recovered key.
    /// </summary>
    public double? AverageLatencyAt(DateTimeOffset now, double? neutralBaselineMs = null)
    {
        lock (_sync)
        {
            if (!_hasLatency)
            {
                return null;
            }

            var ageTicks = now.UtcTicks - _lastLatencyTicks;
            if (ageTicks <= 0)
            {
                return _ewmaLatencyMs;
            }

            var age = TimeSpan.FromTicks(ageTicks);
            if (age >= LatencyStaleThreshold)
            {
                return null;
            }

            if (neutralBaselineMs is not { } baseline)
            {
                return _ewmaLatencyMs;
            }

            var factor = Math.Pow(0.5, age.TotalMilliseconds / LatencyDecayHalfLife.TotalMilliseconds);
            return baseline + ((_ewmaLatencyMs - baseline) * factor);
        }
    }

    /// <summary>Most recent proactive rate-limit telemetry reported on a successful response.</summary>
    public RateLimitFeedback? LastRateLimit => Volatile.Read(ref _lastRateLimit);

    /// <summary>Whether the key can be handed out at <paramref name="now"/>.</summary>
    public bool IsAvailable(DateTimeOffset now) => IsAvailable(now, scope: null, defaultBudget: null);

    /// <summary>Whether the key can be handed out at <paramref name="now"/> for <paramref name="scope"/>.</summary>
    public bool IsAvailable(DateTimeOffset now, string? scope) =>
        IsAvailable(now, scope, defaultBudget: null);

    internal bool IsAvailable(DateTimeOffset now, string? scope, KeyBudget? defaultBudget)
    {
        if (IsDisabled || Interlocked.Read(ref _cooldownUntilTicks) > now.UtcTicks)
        {
            return false;
        }

        if (scope is { Length: > 0 } && Volatile.Read(ref _hasScopedCooldowns))
        {
            lock (_sync)
            {
                if (_scopedCooldowns is not null &&
                    _scopedCooldowns.TryGetValue(scope, out var scopedUntil) &&
                    scopedUntil > now.UtcTicks)
                {
                    return false;
                }
            }
        }

        var budget = Key.Budget ?? defaultBudget;
        if (budget is not null)
        {
            lock (_sync)
            {
                if (!IsWithinBudgetLocked(now, budget, out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Effective cooldown expiry for <paramref name="scope"/> (the later of the global cooldown
    /// and any scope-specific cooldown), or <see langword="null"/> if none is set.
    /// </summary>
    public DateTimeOffset? GetCooldownUntil(string? scope = null) =>
        GetCooldownUntil(scope, now: null, defaultBudget: null);

    internal DateTimeOffset? GetCooldownUntil(string? scope, DateTimeOffset? now, KeyBudget? defaultBudget)
    {
        var ticks = Interlocked.Read(ref _cooldownUntilTicks);

        if (scope is { Length: > 0 } && Volatile.Read(ref _hasScopedCooldowns))
        {
            lock (_sync)
            {
                if (_scopedCooldowns is not null &&
                    _scopedCooldowns.TryGetValue(scope, out var scopedTicks) &&
                    scopedTicks > ticks)
                {
                    ticks = scopedTicks;
                }
            }
        }

        var budget = Key.Budget ?? defaultBudget;
        if (budget is not null && now is { } current)
        {
            lock (_sync)
            {
                if (!IsWithinBudgetLocked(current, budget, out var budgetResetTicks) && budgetResetTicks > ticks)
                {
                    ticks = budgetResetTicks;
                }
            }
        }

        return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>Status at <paramref name="now"/>.</summary>
    public KeyStatus StatusAt(DateTimeOffset now)
    {
        if (IsDisabled)
        {
            return KeyStatus.Disabled;
        }

        return Interlocked.Read(ref _cooldownUntilTicks) > now.UtcTicks ? KeyStatus.Cooling : KeyStatus.Available;
    }

    /// <summary>Projects an immutable, secret-free view of this entry.</summary>
    public KeyState ToState(DateTimeOffset now)
    {
        lock (_sync)
        {
            PruneExpiredScopesLocked(now.UtcTicks);

            IReadOnlyDictionary<string, DateTimeOffset> activeScopes;
            if (_scopedCooldowns is { Count: > 0 })
            {
                var copy = new Dictionary<string, DateTimeOffset>(_scopedCooldowns.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (scope, untilTicks) in _scopedCooldowns)
                {
                    copy[scope] = new DateTimeOffset(untilTicks, TimeSpan.Zero);
                }

                activeScopes = copy;
            }
            else
            {
                activeScopes = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            }

            return new KeyState(
                Key.Id,
                Key.Provider,
                StatusAt(now),
                _cooldownUntilTicks == 0 ? null : new DateTimeOffset(_cooldownUntilTicks, TimeSpan.Zero),
                _lastQuotaClass,
                _consecutiveFailures,
                _inFlight,
                _successCount,
                _failureCount,
                _tokensUsed,
                _lastUsedTicks == 0 ? null : new DateTimeOffset(_lastUsedTicks, TimeSpan.Zero),
                _lastErrorSummary)
            {
                ScopedCooldowns = activeScopes,
            };
        }
    }

    internal SemaphoreSlim Gate { get; }

    internal void UpdateKeyMetadata(ApiKey updated) => Volatile.Write(ref _key, updated);

    internal void Retire()
    {
        Volatile.Write(ref _retired, true);
        if (Volatile.Read(ref _inFlight) == 0)
        {
            DisposeGateOnce();
        }
    }

    internal bool TryAcquireSlot(DateTimeOffset now, string? scope, KeyBudget? defaultBudget, out bool isProbe)
    {
        // Increment in-flight ref-count BEFORE checking _retired so a concurrent Retire() cannot
        // dispose Gate while we are acquiring it.
        Interlocked.Increment(ref _inFlight);

        if (Volatile.Read(ref _retired) || Volatile.Read(ref _gateDisposed) != 0)
        {
            DecrementInFlightAndCheckRetired();
            isProbe = false;
            return false;
        }

        var budget = Key.Budget ?? defaultBudget;

        if (Volatile.Read(ref _needsProbe))
        {
            // Half-open recovery: allow only one probe request through until it succeeds.
            if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
            {
                DecrementInFlightAndCheckRetired();
                isProbe = false;
                return false;
            }

            if (!TryWaitZero())
            {
                Interlocked.Exchange(ref _probeInFlight, 0);
                DecrementInFlightAndCheckRetired();
                isProbe = false;
                return false;
            }

            if (!IsAvailable(now, scope, budget) || Volatile.Read(ref _retired) || !TryReserveBudgetRequest(now, budget))
            {
                Gate.Release();
                Interlocked.Exchange(ref _probeInFlight, 0);
                DecrementInFlightAndCheckRetired();
                isProbe = false;
                return false;
            }

            isProbe = true;
            return true;
        }

        isProbe = false;
        if (!TryWaitZero())
        {
            DecrementInFlightAndCheckRetired();
            return false;
        }

        if (!IsAvailable(now, scope, budget) || Volatile.Read(ref _retired) || !TryReserveBudgetRequest(now, budget))
        {
            Gate.Release();
            DecrementInFlightAndCheckRetired();
            return false;
        }

        return true;
    }

    internal void OnRented(DateTimeOffset now) =>
        Interlocked.Exchange(ref _lastUsedTicks, now.UtcTicks);

    internal void ReleaseSlot(bool isProbe)
    {
        if (isProbe)
        {
            Interlocked.Exchange(ref _probeInFlight, 0);
        }

        Gate.Release();
        DecrementInFlightAndCheckRetired();
    }

    private void DecrementInFlightAndCheckRetired()
    {
        if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _retired))
        {
            DisposeGateOnce();
        }
    }

    internal void RecordSuccess(
        long tokensUsed,
        RateLimitFeedback? rateLimit,
        DateTimeOffset now,
        double? latencyMs,
        string? scope)
    {
        lock (_sync)
        {
            _consecutiveFailures = 0;
            _successCount++;
            var addedTokens = Math.Max(0, tokensUsed);
            _tokensUsed += addedTokens;
            if (addedTokens > 0)
            {
                RollBudgetWindowsLocked(now);
                _minuteTokens += addedTokens;
                _dayTokens += addedTokens;
            }
            _lastQuotaClass = QuotaClass.None;
            _lastErrorSummary = null;
            Volatile.Write(ref _needsProbe, false);

            if (scope is { Length: > 0 })
            {
                if (_scopedCooldowns is not null)
                {
                    _scopedCooldowns.Remove(scope);
                    if (_scopedCooldowns.Count == 0)
                    {
                        Volatile.Write(ref _hasScopedCooldowns, false);
                    }
                }
            }
            else
            {
                Interlocked.Exchange(ref _cooldownUntilTicks, 0);
            }

            if (latencyMs is >= 0)
            {
                _ewmaLatencyMs = _hasLatency
                    ? (_ewmaLatencyMs * (1.0 - LatencyEwmaAlpha)) + (latencyMs.Value * LatencyEwmaAlpha)
                    : latencyMs.Value;
                _lastLatencyTicks = now.UtcTicks;
                _hasLatency = true;
            }

            if (rateLimit is not null)
            {
                Volatile.Write(ref _lastRateLimit, rateLimit);

                // Proactive steering: if the provider reports 0 remaining requests or tokens,
                // cool the key until reset before the next caller hits a 429.
                if (rateLimit.ExhaustedUntil(now) is { } exhaustedUntil)
                {
                    ApplyCooldownLocked(exhaustedUntil.UtcTicks, scope, enableProbe: false);
                }
            }
        }
    }

    internal void RecordFailure(
        KeyVerdict verdict,
        DateTimeOffset now,
        string? scope,
        TimeSpan? probeThreshold)
    {
        lock (_sync)
        {
            PruneExpiredScopesLocked(now.UtcTicks);

            _failureCount++;
            _consecutiveFailures++;
            _lastQuotaClass = verdict.QuotaClass;
            _lastErrorSummary = Truncate(verdict.Reason);

            if (verdict.Outcome == KeyOutcome.Unauthorized)
            {
                Volatile.Write(ref _disabled, true);
                _statusEpochTicks = Math.Max(_statusEpochTicks, now.UtcTicks);
                return;
            }

            if (verdict.Cooldown <= TimeSpan.Zero)
            {
                return;
            }

            var until = (now + verdict.Cooldown).UtcTicks;
            var enableProbe = scope is null && probeThreshold is { } threshold && verdict.Cooldown >= threshold;
            ApplyCooldownLocked(until, scope, enableProbe);
        }
    }

    internal void ApplyGroupCooldown(
        TimeSpan cooldown,
        QuotaClass quotaClass,
        string? reason,
        DateTimeOffset now,
        string? scope,
        TimeSpan? probeThreshold)
    {
        if (cooldown <= TimeSpan.Zero)
        {
            return;
        }

        lock (_sync)
        {
            if (_disabled)
            {
                return;
            }

            _lastQuotaClass = quotaClass;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                _lastErrorSummary = Truncate(reason);
            }

            var until = (now + cooldown).UtcTicks;
            var enableProbe = scope is null && probeThreshold is { } threshold && cooldown >= threshold;
            ApplyCooldownLocked(until, scope, enableProbe);
        }
    }

    internal void Disable(string? reason, long timestampTicks = 0)
    {
        lock (_sync)
        {
            Volatile.Write(ref _disabled, true);
            if (timestampTicks > _statusEpochTicks)
            {
                _statusEpochTicks = timestampTicks;
            }

            _lastQuotaClass = QuotaClass.Auth;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                _lastErrorSummary = Truncate(reason);
            }
        }
    }

    internal void Enable(long timestampTicks = 0)
    {
        lock (_sync)
        {
            Volatile.Write(ref _disabled, false);
            if (timestampTicks > _statusEpochTicks)
            {
                _statusEpochTicks = timestampTicks;
            }

            Volatile.Write(ref _needsProbe, false);
            Interlocked.Exchange(ref _cooldownUntilTicks, 0);
            _scopedCooldowns?.Clear();
            Volatile.Write(ref _hasScopedCooldowns, false);
            _consecutiveFailures = 0;
        }
    }

    /// <summary>
    /// Merges a cluster-replicated CRDT mutation: Max-Register for cooldowns (gated by the
    /// status epoch so a later <see cref="KeyMutationKind.Reinstate"/> cannot be undone by an
    /// older cooldown) and LWW-Register keyed by <see cref="KeyPoolMutation.TimestampTicks"/>
    /// for disable/reinstate.
    /// </summary>
    internal bool ApplyRemoteMutation(KeyPoolMutation mutation, DateTimeOffset now, TimeSpan? probeThreshold)
    {
        lock (_sync)
        {
            switch (mutation.Kind)
            {
                case KeyMutationKind.Cooldown:
                    if (mutation.CooldownUntilTicks <= now.UtcTicks)
                    {
                        return false;
                    }

                    // Causal epoch barrier: ignore cooldowns authored before a later Reinstate/Disable.
                    if (mutation.TimestampTicks > 0 && mutation.TimestampTicks < _statusEpochTicks)
                    {
                        return false;
                    }

                    _lastQuotaClass = mutation.QuotaClass;
                    if (!string.IsNullOrWhiteSpace(mutation.Reason))
                    {
                        _lastErrorSummary = Truncate(mutation.Reason);
                    }

                    var duration = mutation.TimestampTicks > 0
                        ? TimeSpan.FromTicks(Math.Max(0, mutation.CooldownUntilTicks - mutation.TimestampTicks))
                        : TimeSpan.FromTicks(Math.Max(0, mutation.CooldownUntilTicks - now.UtcTicks));
                    var enableProbe = mutation.Scope is null && probeThreshold is { } threshold && duration >= threshold;
                    ApplyCooldownLocked(mutation.CooldownUntilTicks, mutation.Scope, enableProbe);
                    return true;

                case KeyMutationKind.Disable:
                    if (mutation.TimestampTicks < _statusEpochTicks)
                    {
                        return false;
                    }

                    _statusEpochTicks = mutation.TimestampTicks;
                    Volatile.Write(ref _disabled, true);
                    _lastQuotaClass = mutation.QuotaClass == QuotaClass.None ? QuotaClass.Auth : mutation.QuotaClass;
                    if (!string.IsNullOrWhiteSpace(mutation.Reason))
                    {
                        _lastErrorSummary = Truncate(mutation.Reason);
                    }

                    return true;

                case KeyMutationKind.Reinstate:
                    if (mutation.TimestampTicks < _statusEpochTicks)
                    {
                        return false;
                    }

                    _statusEpochTicks = mutation.TimestampTicks;
                    Volatile.Write(ref _disabled, false);
                    Volatile.Write(ref _needsProbe, false);
                    Interlocked.Exchange(ref _cooldownUntilTicks, 0);
                    _scopedCooldowns?.Clear();
                    Volatile.Write(ref _hasScopedCooldowns, false);
                    _consecutiveFailures = 0;
                    return true;

                default:
                    return false;
            }
        }
    }

    internal PersistedKeyState Export(DateTimeOffset now)
    {
        lock (_sync)
        {
            PruneExpiredScopesLocked(now.UtcTicks);

            Dictionary<string, long>? scopes = null;
            if (_scopedCooldowns is { Count: > 0 })
            {
                scopes = new Dictionary<string, long>(_scopedCooldowns, StringComparer.OrdinalIgnoreCase);
            }

            return new PersistedKeyState
            {
                KeyId = Key.Id,
                Disabled = _disabled,
                CooldownUntilTicks = _cooldownUntilTicks,
                LastUsedTicks = _lastUsedTicks,
                ConsecutiveFailures = _consecutiveFailures,
                SuccessCount = _successCount,
                FailureCount = _failureCount,
                TokensUsed = _tokensUsed,
                LastQuotaClass = _lastQuotaClass,
                LastErrorSummary = _lastErrorSummary,
                ScopedCooldownUntilTicks = scopes,
            };
        }
    }

    internal void Import(PersistedKeyState state)
    {
        lock (_sync)
        {
            Volatile.Write(ref _disabled, state.Disabled);
            Interlocked.Exchange(ref _lastUsedTicks, Math.Max(0, state.LastUsedTicks));
            _consecutiveFailures = Math.Max(0, state.ConsecutiveFailures);
            _successCount = Math.Max(0, state.SuccessCount);
            _failureCount = Math.Max(0, state.FailureCount);
            _tokensUsed = Math.Max(0, state.TokensUsed);
            _lastQuotaClass = state.LastQuotaClass;
            _lastErrorSummary = Truncate(state.LastErrorSummary);

            // Restoring a cooldown must never shorten one this process already recorded.
            var restored = Math.Max(0, state.CooldownUntilTicks);
            if (restored > Interlocked.Read(ref _cooldownUntilTicks))
            {
                Interlocked.Exchange(ref _cooldownUntilTicks, restored);
            }

            if (state.ScopedCooldownUntilTicks is { Count: > 0 })
            {
                _scopedCooldowns ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var (scope, untilTicks) in state.ScopedCooldownUntilTicks)
                {
                    if (string.IsNullOrWhiteSpace(scope) || untilTicks <= 0)
                    {
                        continue;
                    }

                    if (!_scopedCooldowns.TryGetValue(scope, out var existing) || untilTicks > existing)
                    {
                        _scopedCooldowns[scope] = untilTicks;
                        Volatile.Write(ref _hasScopedCooldowns, true);
                    }
                }
            }
        }
    }

    private bool TryWaitZero()
    {
        try
        {
            return Gate.Wait(0, CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void DisposeGateOnce()
    {
        if (Interlocked.Exchange(ref _gateDisposed, 1) == 0)
        {
            Gate.Dispose();
        }
    }

    private void ApplyCooldownLocked(long untilTicks, string? scope, bool enableProbe)
    {
        if (scope is { Length: > 0 })
        {
            _scopedCooldowns ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!_scopedCooldowns.TryGetValue(scope, out var existing) || untilTicks > existing)
            {
                _scopedCooldowns[scope] = untilTicks;
                Volatile.Write(ref _hasScopedCooldowns, true);
            }

            return;
        }

        // Two concurrent 429s on one key must not shorten the lock, so a cooldown only ever
        // moves forward. Only activate half-open probing when this call actually advances the lock.
        if (untilTicks > Interlocked.Read(ref _cooldownUntilTicks))
        {
            Interlocked.Exchange(ref _cooldownUntilTicks, untilTicks);
            if (enableProbe)
            {
                Volatile.Write(ref _needsProbe, true);
            }
        }
    }

    private void PruneExpiredScopesLocked(long nowTicks)
    {
        if (_scopedCooldowns is null || _scopedCooldowns.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var (scope, untilTicks) in _scopedCooldowns)
        {
            if (untilTicks <= nowTicks)
            {
                expired ??= [];
                expired.Add(scope);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var scope in expired)
        {
            _scopedCooldowns.Remove(scope);
        }

        if (_scopedCooldowns.Count == 0)
        {
            Volatile.Write(ref _hasScopedCooldowns, false);
        }
    }

    private bool TryReserveBudgetRequest(DateTimeOffset now, KeyBudget? budget)
    {
        if (budget is null)
        {
            return true;
        }

        lock (_sync)
        {
            if (!IsWithinBudgetLocked(now, budget, out _))
            {
                return false;
            }

            _minuteRequests++;
            return true;
        }
    }

    private bool IsWithinBudgetLocked(DateTimeOffset now, KeyBudget budget, out long resetTicks)
    {
        RollBudgetWindowsLocked(now);

        // Sliding-window counter approximation prevents 2x bursts across :59 / :00 minute boundaries.
        var elapsedInMinute = now.UtcTicks % TimeSpan.TicksPerMinute;
        var prevWeight = 1.0 - ((double)elapsedInMinute / TimeSpan.TicksPerMinute);

        if (budget.RequestsPerMinute is { } rpm)
        {
            var effectiveRequests = (_prevMinuteRequests * prevWeight) + _minuteRequests;
            if (effectiveRequests >= rpm)
            {
                resetTicks = ComputeSlidingResetTicks(now, _minuteBucket, _prevMinuteRequests, _minuteRequests, rpm);
                return false;
            }
        }

        if (budget.TokensPerMinute is { } tpm)
        {
            var effectiveTokens = (_prevMinuteTokens * prevWeight) + _minuteTokens;
            if (effectiveTokens >= tpm)
            {
                resetTicks = ComputeSlidingResetTicks(now, _minuteBucket, _prevMinuteTokens, _minuteTokens, tpm);
                return false;
            }
        }

        if (budget.TokensPerDay is { } tpd && _dayTokens >= tpd)
        {
            resetTicks = (_dayBucket + 1) * TimeSpan.TicksPerDay;
            return false;
        }

        resetTicks = 0;
        return true;
    }

    private static long ComputeSlidingResetTicks(
        DateTimeOffset now,
        long minuteBucket,
        double prevCount,
        double currCount,
        double limit)
    {
        if (currCount >= limit || prevCount <= 0)
        {
            return (minuteBucket + 1) * TimeSpan.TicksPerMinute;
        }

        // Solve: prevCount * (1 - f) + currCount < limit  =>  f > 1 - (limit - currCount) / prevCount
        var requiredFraction = Math.Clamp(1.0 - ((limit - currCount) / prevCount), 0.0, 1.0);
        var targetTicks = (minuteBucket * TimeSpan.TicksPerMinute)
            + (long)Math.Ceiling(requiredFraction * TimeSpan.TicksPerMinute)
            + TimeSpan.TicksPerMillisecond;

        return Math.Max(targetTicks, now.UtcTicks + TimeSpan.TicksPerMillisecond);
    }

    private void RollBudgetWindowsLocked(DateTimeOffset now)
    {
        var minuteId = now.UtcTicks / TimeSpan.TicksPerMinute;
        if (minuteId != _minuteBucket)
        {
            if (minuteId == _minuteBucket + 1)
            {
                _prevMinuteRequests = _minuteRequests;
                _prevMinuteTokens = _minuteTokens;
            }
            else
            {
                _prevMinuteRequests = 0;
                _prevMinuteTokens = 0;
            }

            _minuteBucket = minuteId;
            _minuteRequests = 0;
            _minuteTokens = 0;
        }

        var dayId = now.UtcTicks / TimeSpan.TicksPerDay;
        if (dayId != _dayBucket)
        {
            _dayBucket = dayId;
            _dayTokens = 0;
        }
    }

    private static string? Truncate(string? value) =>
        value is null || value.Length <= ErrorSummaryLength ? value : value[..ErrorSummaryLength];
}
