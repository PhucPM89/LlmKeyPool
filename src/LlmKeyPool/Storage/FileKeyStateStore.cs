using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlmKeyPool.Storage;

/// <summary>
/// Writes pool health to a JSON file so cooldowns outlive the process.
/// </summary>
/// <remarks>
/// Snapshots hold fingerprints, never key values, so the file is not a credential store.
/// Writes go to a temporary file and are then moved into place, so a crash mid-write leaves
/// the previous snapshot intact rather than a truncated one.
/// </remarks>
public sealed class FileKeyStateStore : IKeyStateStore, IDisposable
{
    private readonly string _path;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>Creates a store backed by <paramref name="path"/>.</summary>
    public FileKeyStateStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    /// <inheritdoc />
    public async ValueTask<KeyPoolSnapshot?> LoadAsync(string poolName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);

        if (!File.Exists(_path))
        {
            return null;
        }

        await using var stream = new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);

        var snapshot = await JsonSerializer
            .DeserializeAsync(stream, KeyPoolJsonContext.Default.KeyPoolSnapshot, cancellationToken)
            .ConfigureAwait(false);

        // A file left over from a differently named pool describes different keys.
        return snapshot is not null && string.Equals(snapshot.PoolName, poolName, StringComparison.Ordinal)
            ? snapshot
            : null;
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(KeyPoolSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";

            try
            {
                await using (var stream = new FileStream(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await JsonSerializer
                        .SerializeAsync(stream, snapshot, KeyPoolJsonContext.Default.KeyPoolSnapshot, cancellationToken)
                        .ConfigureAwait(false);
                }

                File.Move(temporary, _path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                    // Best-effort cleanup; let the original failure surface.
                }

                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Releases the internal write synchronization primitive.</summary>
    public void Dispose() => _writeGate.Dispose();
}

/// <summary>
/// Source-generated serialisation for <see cref="KeyPoolSnapshot"/>, so persistence keeps
/// working under trimming and native AOT.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KeyPoolSnapshot))]
public sealed partial class KeyPoolJsonContext : JsonSerializerContext;
