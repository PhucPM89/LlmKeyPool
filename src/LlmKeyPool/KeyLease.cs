namespace LlmKeyPool;

/// <summary>
/// The concrete lease handed out by <see cref="KeyPool"/>.
/// </summary>
/// <remarks>
/// Reporting is first-write-wins rather than an error on the second call. A lease is usually
/// reported inside a <c>try</c> and disposed in a <c>finally</c>, and throwing from the second
/// report would mask the original failure.
/// </remarks>
internal sealed class KeyLease : IKeyLease
{
    private readonly KeyPool _pool;
    private readonly KeyEntry _entry;
    private readonly string? _scope;
    private readonly long _rentedTimestamp;
    private readonly bool _isProbe;
    private long _firstTokenTimestamp;
    private int _disposed;
    private KeyVerdict? _verdict;

    internal KeyLease(
        KeyPool pool,
        KeyEntry entry,
        int attempt,
        string? scope,
        long rentedTimestamp,
        bool isProbe)
    {
        _pool = pool;
        _entry = entry;
        Attempt = attempt;
        _scope = scope;
        _rentedTimestamp = rentedTimestamp;
        _isProbe = isProbe;
    }

    public ApiKey Key => _entry.Key;

    public int Attempt { get; }

    internal KeyVerdict? Verdict => Volatile.Read(ref _verdict);

    public void ReportSuccess(long tokensUsed = 0) =>
        ReportSuccess(tokensUsed, rateLimit: null);

    public void ReportSuccess(long tokensUsed, RateLimitFeedback? rateLimit)
    {
        if (Interlocked.CompareExchange(ref _verdict, KeyVerdict.Success, null) is not null)
        {
            return;
        }

        var endTimestamp = Interlocked.Read(ref _firstTokenTimestamp);
        _pool.ApplySuccess(_entry, tokensUsed, rateLimit, _rentedTimestamp, endTimestamp, _scope);
    }

    public void RecordFirstToken() =>
        Interlocked.CompareExchange(ref _firstTokenTimestamp, _pool.TimeProvider.GetTimestamp(), 0);

    public KeyVerdict ReportFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return Apply(() => _pool.Classify(_entry, statusCode: null, headers: null, exception.Message, exception));
    }

    public KeyVerdict ReportFailure(
        int statusCode,
        IReadOnlyDictionary<string, string>? headers = null,
        string? message = null)
        => Apply(() => _pool.Classify(_entry, statusCode, headers, message, exception: null));

    public void ReportVerdict(KeyVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        Apply(() => verdict);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _entry.ReleaseSlot(_isProbe);
        _pool.NotifySlotAvailable();
        return ValueTask.CompletedTask;
    }

    /// <summary>Records success if the caller never reported anything.</summary>
    internal void ReportSuccessIfUnreported() => ReportSuccess();

    private KeyVerdict Apply(Func<KeyVerdict> classify)
    {
        var existing = Volatile.Read(ref _verdict);
        if (existing is not null)
        {
            return existing;
        }

        var verdict = classify();
        var previous = Interlocked.CompareExchange(ref _verdict, verdict, null);
        if (previous is not null)
        {
            return previous;
        }

        if (verdict.Outcome == KeyOutcome.Success)
        {
            var endTimestamp = Interlocked.Read(ref _firstTokenTimestamp);
            _pool.ApplySuccess(_entry, tokensUsed: 0, rateLimit: null, _rentedTimestamp, endTimestamp, _scope);
        }
        else
        {
            _pool.ApplyFailure(_entry, verdict, _scope);
        }

        return verdict;
    }
}
