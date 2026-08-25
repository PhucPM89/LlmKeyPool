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
    private int _disposed;
    private KeyVerdict? _verdict;

    internal KeyLease(KeyPool pool, KeyEntry entry, int attempt)
    {
        _pool = pool;
        _entry = entry;
        Attempt = attempt;
    }

    public ApiKey Key => _entry.Key;

    public int Attempt { get; }

    internal KeyVerdict? Verdict => _verdict;

    public void ReportSuccess(long tokensUsed = 0)
    {
        if (_verdict is not null)
        {
            return;
        }

        _verdict = KeyVerdict.Success;
        _pool.ApplySuccess(_entry, tokensUsed);
    }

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

        _entry.OnReleased();
        _entry.Gate.Release();
        return ValueTask.CompletedTask;
    }

    /// <summary>Records success if the caller never reported anything.</summary>
    internal void ReportSuccessIfUnreported() => ReportSuccess();

    private KeyVerdict Apply(Func<KeyVerdict> classify)
    {
        if (_verdict is not null)
        {
            return _verdict;
        }

        var verdict = classify();
        _verdict = verdict;

        if (verdict.Outcome == KeyOutcome.Success)
        {
            _pool.ApplySuccess(_entry, tokensUsed: 0);
        }
        else
        {
            _pool.ApplyFailure(_entry, verdict);
        }

        return verdict;
    }
}
