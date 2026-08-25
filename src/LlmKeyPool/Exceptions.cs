namespace LlmKeyPool;

/// <summary>
/// Thrown when no key can be handed out.
/// </summary>
/// <remarks>
/// <see cref="EarliestAvailableAt"/> is the actionable part: a batch job should park until then
/// rather than retry immediately, and a request handler can surface it as a <c>Retry-After</c>.
/// </remarks>
public sealed class NoKeyAvailableException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public NoKeyAvailableException(
        string poolName,
        DateTimeOffset? earliestAvailableAt,
        IReadOnlyList<KeyState> states,
        string message)
        : base(message)
    {
        PoolName = poolName;
        EarliestAvailableAt = earliestAvailableAt;
        States = states;
    }

    /// <summary>The pool that had nothing to give.</summary>
    public string PoolName { get; }

    /// <summary>When the soonest key leaves cooldown, or <see langword="null"/> if every key is disabled.</summary>
    public DateTimeOffset? EarliestAvailableAt { get; }

    /// <summary>Health of every key at the moment of failure. Contains no secret material.</summary>
    public IReadOnlyList<KeyState> States { get; }
}

/// <summary>
/// Thrown by <see cref="IKeyPool.ExecuteAsync"/> when every attempt failed. The last provider
/// error is preserved as <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class KeyPoolExhaustedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public KeyPoolExhaustedException(
        string poolName,
        int attempts,
        IReadOnlyList<string> keysTried,
        string message,
        Exception? innerException)
        : base(message, innerException)
    {
        PoolName = poolName;
        Attempts = attempts;
        KeysTried = keysTried;
    }

    /// <summary>The pool that ran out of usable keys.</summary>
    public string PoolName { get; }

    /// <summary>How many keys were tried.</summary>
    public int Attempts { get; }

    /// <summary>Fingerprints of the keys that were tried, in order.</summary>
    public IReadOnlyList<string> KeysTried { get; }
}
