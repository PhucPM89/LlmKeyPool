using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// An <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> backed by an <see cref="IKeyPool"/>:
/// caches one generator per credential, rotates on rate limits or transient faults, and reports
/// token usage back to the pool.
/// </summary>
public sealed class PooledEmbeddingGenerator<TInput, TEmbedding> : IEmbeddingGenerator<TInput, TEmbedding>
    where TEmbedding : Embedding
{
    private readonly IKeyPool _pool;
    private readonly Func<ApiKey, IEmbeddingGenerator<TInput, TEmbedding>> _generatorFactory;
    private readonly PooledChatClientOptions _options;
    private readonly ConcurrentDictionary<string, IEmbeddingGenerator<TInput, TEmbedding>> _generators = new(StringComparer.Ordinal);
    private readonly EmbeddingGeneratorMetadata _metadata;
    private int _disposed;

    /// <summary>Creates a pooled embedding generator.</summary>
    public PooledEmbeddingGenerator(
        IKeyPool pool,
        Func<ApiKey, IEmbeddingGenerator<TInput, TEmbedding>> generatorFactory,
        PooledChatClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(generatorFactory);

        _pool = pool;
        _generatorFactory = generatorFactory;
        _options = options ?? new PooledChatClientOptions();
        _metadata = new EmbeddingGeneratorMetadata(nameof(PooledEmbeddingGenerator<TInput, TEmbedding>));
    }

    /// <inheritdoc />
    public async Task<GeneratedEmbeddings<TEmbedding>> GenerateAsync(
        IEnumerable<TInput> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var materialized = values as IReadOnlyList<TInput> ?? values.ToList();
        var maxAttempts = _options.MaxKeyAttempts;
        var tried = new List<string>(maxAttempts);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            IKeyLease lease;
            try
            {
                var rent = new RentOptions
                {
                    RequireTag = _options.RequireTag,
                    Scope = _options.UseModelAsScope ? options?.ModelId : null,
                    Exclude = tried,
                    MaxWait = _options.MaxWait,
                    MaxSlotWait = _options.MaxSlotWait,
                };

                lease = await _pool.RentAsync(rent, cancellationToken).ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastError is not null)
            {
                break;
            }

            await using (lease.ConfigureAwait(false))
            {
                tried.Add(lease.Key.Id);
                var generator = _generators.GetOrAdd(lease.Key.Id, _ => _generatorFactory(lease.Key));

                try
                {
                    var result = await generator
                        .GenerateAsync(materialized, options, cancellationToken)
                        .ConfigureAwait(false);

                    var tokens = result.Usage?.TotalTokenCount ?? result.Usage?.InputTokenCount ?? 0;
                    lease.ReportSuccess(tokens);
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    var verdict = ExceptionFailureExtractor.ReportFailure(lease, exception, _options.ClassifyException);
                    if (!verdict.ShouldRotate)
                    {
                        throw;
                    }
                }
            }
        }

        throw new KeyPoolExhaustedException(
            _pool.Name,
            tried.Count,
            tried,
            $"Key pool '{_pool.Name}' exhausted after {tried.Count} key attempt(s).",
            lastError);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(EmbeddingGeneratorMetadata))
        {
            return _metadata;
        }

        if (serviceType == typeof(IKeyPool))
        {
            return _pool;
        }

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var generator in _generators.Values)
        {
            generator.Dispose();
        }

        _generators.Clear();
    }
}
