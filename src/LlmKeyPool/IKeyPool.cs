namespace LlmKeyPool;

/// <summary>
/// A reserved key plus its concurrency slot. Dispose to release the slot.
/// </summary>
/// <remarks>
/// Report the attempt's result before disposing. A lease disposed without a report releases the
/// slot and records nothing, which is the right behaviour for a cancelled call but hides real
/// failures if it becomes the norm.
/// </remarks>
public interface IKeyLease : IAsyncDisposable
{
    /// <summary>The credential to use.</summary>
    ApiKey Key { get; }

    /// <summary>1-based attempt number within one <see cref="IKeyPool.ExecuteAsync"/> call.</summary>
    int Attempt { get; }

    /// <summary>Records success and clears the key's failure streak.</summary>
    /// <param name="tokensUsed">Tokens consumed, if the provider reported them.</param>
    void ReportSuccess(long tokensUsed = 0);

    /// <summary>
    /// Records success along with proactive rate-limit headroom reported by the provider on the
    /// response headers.
    /// </summary>
    void ReportSuccess(long tokensUsed, RateLimitFeedback? rateLimit) => ReportSuccess(tokensUsed);

    /// <summary>
    /// Marks the arrival of the first token (TTFT) on a streaming call so adaptive latency
    /// tracking measures time-to-first-token rather than total generation duration.
    /// </summary>
    void RecordFirstToken() { }

    /// <summary>Classifies <paramref name="exception"/> through the pool's policy and applies the verdict.</summary>
    KeyVerdict ReportFailure(Exception exception);

    /// <summary>Classifies a failed HTTP response through the pool's policy and applies the verdict.</summary>
    /// <param name="statusCode">The response status code.</param>
    /// <param name="headers">Response headers, matched case-insensitively.</param>
    /// <param name="message">Provider error text — usually the only source of the quota dimension.</param>
    KeyVerdict ReportFailure(
        int statusCode,
        IReadOnlyDictionary<string, string>? headers = null,
        string? message = null);

    /// <summary>Applies a verdict the caller classified itself.</summary>
    void ReportVerdict(KeyVerdict verdict);
}

/// <summary>
/// A pool of interchangeable credentials that tracks which ones are usable right now.
/// </summary>
/// <remarks>
/// The pool never issues a request. It decides <em>which credential</em> a call should use and
/// records what the provider said about it — the concern retry libraries deliberately leave open.
/// </remarks>
public interface IKeyPool
{
    /// <summary>The pool's name, as registered.</summary>
    string Name { get; }

    /// <summary>The soonest a key becomes usable, or <see langword="null"/> if one already is.</summary>
    DateTimeOffset? EarliestAvailableAt { get; }

    /// <summary>Reserves a key and a concurrency slot.</summary>
    /// <exception cref="NoKeyAvailableException">No key is usable within the allowed wait.</exception>
    ValueTask<IKeyLease> RentAsync(RentOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="action"/> against a rented key, rotating to another key when the
    /// failure is one the credential is responsible for.
    /// </summary>
    /// <exception cref="KeyPoolExhaustedException">Every attempt failed.</exception>
    Task<T> ExecuteAsync<T>(
        Func<IKeyLease, CancellationToken, Task<T>> action,
        ExecuteOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Current health of every key. Contains no secret material.</summary>
    IReadOnlyList<KeyState> Inspect();

    /// <summary>Captures pool health for persistence.</summary>
    KeyPoolSnapshot ExportState();

    /// <summary>
    /// Restores previously captured health. Cooldowns are merged forward, never shortened.
    /// </summary>
    void ImportState(KeyPoolSnapshot snapshot);

    /// <summary>Writes the current snapshot to the configured <see cref="Storage.IKeyStateStore"/>.</summary>
    ValueTask SaveStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Re-enables a key that was disabled or is cooling.</summary>
    bool Reinstate(string keyId) => false;

    /// <summary>Withdraws a key from service until explicitly reinstated.</summary>
    bool Disable(string keyId, string? reason = null) => false;
}
