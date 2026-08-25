namespace LlmKeyPool;

/// <summary>
/// The live health record for one key inside a pool. Selectors read it; only the pool writes it.
/// </summary>
public sealed class KeyEntry
{
    private const int ErrorSummaryLength = 300;

    // net8.0 has no System.Threading.Lock, so this stays a plain monitor object.
    private readonly object _sync = new();

    private long _cooldownUntilTicks;
    private long _lastUsedTicks;
    private bool _disabled;
    private int _inFlight;
    private int _consecutiveFailures;
    private long _successCount;
    private long _failureCount;
    private long _tokensUsed;
    private QuotaClass _lastQuotaClass = QuotaClass.None;
    private string? _lastErrorSummary;

    internal KeyEntry(ApiKey key, int maxConcurrency)
    {
        Key = key;
        MaxConcurrency = maxConcurrency;
        Gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    /// <summary>The credential this entry tracks.</summary>
    public ApiKey Key { get; }

    /// <summary>Effective concurrency cap for this key.</summary>
    public int MaxConcurrency { get; }

    /// <summary>Requests currently holding a slot on this key.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Whether the key has been permanently withdrawn.</summary>
    public bool IsDisabled => Volatile.Read(ref _disabled);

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

    /// <summary>Whether the key can be handed out at <paramref name="now"/>.</summary>
    public bool IsAvailable(DateTimeOffset now) =>
        !IsDisabled && Interlocked.Read(ref _cooldownUntilTicks) <= now.UtcTicks;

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
                _lastErrorSummary);
        }
    }

    internal SemaphoreSlim Gate { get; }

    internal void OnRented(DateTimeOffset now)
    {
        Interlocked.Increment(ref _inFlight);
        Interlocked.Exchange(ref _lastUsedTicks, now.UtcTicks);
    }

    internal void OnReleased() => Interlocked.Decrement(ref _inFlight);

    internal void RecordSuccess(long tokensUsed)
    {
        lock (_sync)
        {
            _consecutiveFailures = 0;
            _successCount++;
            _tokensUsed += Math.Max(0, tokensUsed);
            _lastQuotaClass = QuotaClass.None;
            _lastErrorSummary = null;
            Interlocked.Exchange(ref _cooldownUntilTicks, 0);
        }
    }

    internal void RecordFailure(KeyVerdict verdict, DateTimeOffset now)
    {
        lock (_sync)
        {
            _failureCount++;
            _consecutiveFailures++;
            _lastQuotaClass = verdict.QuotaClass;
            _lastErrorSummary = Truncate(verdict.Reason);

            if (verdict.Outcome == KeyOutcome.Unauthorized)
            {
                Volatile.Write(ref _disabled, true);
                return;
            }

            if (verdict.Cooldown <= TimeSpan.Zero)
            {
                return;
            }

            // Two concurrent 429s on one key must not shorten the lock, so a cooldown only ever
            // moves forward.
            var until = (now + verdict.Cooldown).UtcTicks;
            if (until > Interlocked.Read(ref _cooldownUntilTicks))
            {
                Interlocked.Exchange(ref _cooldownUntilTicks, until);
            }
        }
    }

    internal void Enable()
    {
        lock (_sync)
        {
            Volatile.Write(ref _disabled, false);
            Interlocked.Exchange(ref _cooldownUntilTicks, 0);
            _consecutiveFailures = 0;
        }
    }

    internal PersistedKeyState Export()
    {
        lock (_sync)
        {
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
            };
        }
    }

    internal void Import(PersistedKeyState state)
    {
        lock (_sync)
        {
            _disabled = state.Disabled;
            _lastUsedTicks = Math.Max(0, state.LastUsedTicks);
            _consecutiveFailures = Math.Max(0, state.ConsecutiveFailures);
            _successCount = Math.Max(0, state.SuccessCount);
            _failureCount = Math.Max(0, state.FailureCount);
            _tokensUsed = Math.Max(0, state.TokensUsed);
            _lastQuotaClass = state.LastQuotaClass;
            _lastErrorSummary = Truncate(state.LastErrorSummary);

            // Restoring a cooldown must never shorten one this process already recorded.
            var restored = Math.Max(0, state.CooldownUntilTicks);
            if (restored > _cooldownUntilTicks)
            {
                Interlocked.Exchange(ref _cooldownUntilTicks, restored);
            }
        }
    }

    private static string? Truncate(string? value) =>
        value is null || value.Length <= ErrorSummaryLength ? value : value[..ErrorSummaryLength];
}
