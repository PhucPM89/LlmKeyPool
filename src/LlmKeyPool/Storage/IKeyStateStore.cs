using System.Collections.Concurrent;

namespace LlmKeyPool.Storage;

/// <summary>
/// Persists pool health so cooldowns survive a process restart.
/// </summary>
public interface IKeyStateStore
{
    /// <summary>Reads the last snapshot for <paramref name="poolName"/>, or <see langword="null"/> if none.</summary>
    ValueTask<KeyPoolSnapshot?> LoadAsync(string poolName, CancellationToken cancellationToken = default);

    /// <summary>Writes a snapshot.</summary>
    ValueTask SaveAsync(KeyPoolSnapshot snapshot, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps snapshots in memory. The default: state survives for the life of the process and no
/// further.
/// </summary>
public sealed class InMemoryKeyStateStore : IKeyStateStore
{
    private readonly ConcurrentDictionary<string, KeyPoolSnapshot> _snapshots = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<KeyPoolSnapshot?> LoadAsync(string poolName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<KeyPoolSnapshot?>(_snapshots.GetValueOrDefault(poolName));
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(KeyPoolSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        _snapshots[snapshot.PoolName] = snapshot;
        return ValueTask.CompletedTask;
    }
}
