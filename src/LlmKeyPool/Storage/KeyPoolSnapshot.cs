namespace LlmKeyPool;

/// <summary>
/// One key's persisted health, addressed by its log-safe <see cref="ApiKey.Id"/>.
/// </summary>
/// <remarks>
/// Deliberately contains no secret material. A snapshot can be written to a mounted volume, a
/// blob, or a shared cache without becoming a credential leak.
/// </remarks>
public sealed class PersistedKeyState
{
    /// <summary>The key's fingerprint.</summary>
    public required string KeyId { get; init; }

    /// <summary>Whether the key was withdrawn.</summary>
    public bool Disabled { get; init; }

    /// <summary>Cooldown expiry as UTC ticks, or zero for none.</summary>
    public long CooldownUntilTicks { get; init; }

    /// <summary>Last hand-out time as UTC ticks, or zero if never used.</summary>
    public long LastUsedTicks { get; init; }

    /// <summary>Failures since the last success.</summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>Successful attempts.</summary>
    public long SuccessCount { get; init; }

    /// <summary>Failed attempts.</summary>
    public long FailureCount { get; init; }

    /// <summary>Tokens reported through <see cref="IKeyLease.ReportSuccess(long)"/>.</summary>
    public long TokensUsed { get; init; }

    /// <summary>Budget reported as exhausted by the most recent failure.</summary>
    public QuotaClass LastQuotaClass { get; init; }

    /// <summary>Truncated text of the most recent failure.</summary>
    public string? LastErrorSummary { get; init; }

    /// <summary>Per-scope (e.g. per-model) cooldown expiry timestamps as UTC ticks.</summary>
    public IReadOnlyDictionary<string, long>? ScopedCooldownUntilTicks { get; init; }
}

/// <summary>
/// A pool's health at a point in time, as written to an <see cref="Storage.IKeyStateStore"/>.
/// </summary>
/// <remarks>
/// Persistence matters because the expensive state is the long one. A day-class cooldown that
/// evaporates on redeploy sends the next request straight back into an empty budget.
/// </remarks>
public sealed class KeyPoolSnapshot
{
    /// <summary>Current schema version written by this library.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Schema version of this snapshot.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Pool the snapshot belongs to.</summary>
    public required string PoolName { get; init; }

    /// <summary>When the snapshot was taken.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Round-robin cursor, so rotation resumes where it left off.</summary>
    public long Cursor { get; init; }

    /// <summary>Per-key health.</summary>
    public IReadOnlyList<PersistedKeyState> Keys { get; init; } = [];
}
