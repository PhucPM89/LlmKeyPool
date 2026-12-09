namespace LlmKeyPool.Coordination;

/// <summary>Kind of cluster-replicated key health mutation.</summary>
public enum KeyMutationKind
{
    /// <summary>Cooldown applied to a key (or a specific scope on that key). Merged as a Max-Register CRDT.</summary>
    Cooldown,

    /// <summary>Key withdrawn from service. Merged as a Last-Write-Wins (LWW) register.</summary>
    Disable,

    /// <summary>Key returned to service. Merged as a Last-Write-Wins (LWW) register.</summary>
    Reinstate,
}

/// <summary>
/// Compact, secret-free delta describing a single health transition on one key, suitable for
/// real-time Pub/Sub fanout and CRDT state merging across cluster nodes.
/// </summary>
public sealed record KeyPoolMutation
{
    /// <summary>Name of the pool this mutation belongs to.</summary>
    public required string PoolName { get; init; }

    /// <summary>Log-safe <see cref="ApiKey.Id"/> fingerprint.</summary>
    public required string KeyId { get; init; }

    /// <summary>Mutation type.</summary>
    public required KeyMutationKind Kind { get; init; }

    /// <summary>Author timestamp in UTC ticks, used as the LWW tie-breaker for disable/reinstate.</summary>
    public long TimestampTicks { get; init; }

    /// <summary>Cooldown expiry in UTC ticks (used when <see cref="Kind"/> is <see cref="KeyMutationKind.Cooldown"/>).</summary>
    public long CooldownUntilTicks { get; init; }

    /// <summary>Optional quota scope (such as a model name) for scoped cooldowns.</summary>
    public string? Scope { get; init; }

    /// <summary>Quota dimension associated with the mutation.</summary>
    public QuotaClass QuotaClass { get; init; }

    /// <summary>Short, log-safe explanation.</summary>
    public string? Reason { get; init; }

    /// <summary>Origin node identifier so publishers can ignore echoes of their own mutations.</summary>
    public string? OriginNodeId { get; init; }
}

/// <summary>
/// Real-time cluster coordinator for sharing key health across processes using a local-first CRDT
/// model. The rent hot path stays 100% in-memory; mutations replicate asynchronously and merge
/// conflict-free.
/// </summary>
public interface IKeyPoolCoordinator
{
    /// <summary>Publishes a local mutation to the cluster. Implementations should be atomic and fail-open.</summary>
    ValueTask PublishAsync(KeyPoolMutation mutation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes a pool to incoming remote mutations. Dispose the returned handle to unsubscribe.
    /// </summary>
    IDisposable Subscribe(string poolName, Action<KeyPoolMutation> onRemoteMutation);

    /// <summary>
    /// Fetches current merged cluster mutations for <paramref name="poolName"/> on startup or
    /// anti-entropy reconciliation.
    /// </summary>
    ValueTask<IReadOnlyList<KeyPoolMutation>> FetchAllAsync(
        string poolName,
        CancellationToken cancellationToken = default);
}
