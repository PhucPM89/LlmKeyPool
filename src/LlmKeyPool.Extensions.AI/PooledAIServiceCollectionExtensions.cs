using LlmKeyPool.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// Registers pooled <see cref="IChatClient"/> and <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>
/// pipelines in dependency injection.
/// </summary>
public static class PooledAIServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="IChatClient"/> backed by the named <see cref="IKeyPool"/> and
    /// returns a <see cref="ChatClientBuilder"/> so callers can compose middleware such as
    /// <c>UseFunctionInvocation()</c> and <c>UseOpenTelemetry()</c>.
    /// </summary>
    public static ChatClientBuilder AddPooledChatClient(
        this IServiceCollection services,
        string poolName,
        Func<IServiceProvider, ApiKey, IChatClient> clientFactory,
        Action<PooledChatClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);
        ArgumentNullException.ThrowIfNull(clientFactory);

        return services.AddChatClient(provider =>
        {
            var options = new PooledChatClientOptions();
            configure?.Invoke(options);

            var pool = provider.GetRequiredService<IKeyPoolProvider>().Get(poolName);
            return new PooledChatClient(pool, key => clientFactory(provider, key), options);
        });
    }

    /// <summary>
    /// Registers a keyed <see cref="IChatClient"/> backed by the named <see cref="IKeyPool"/> and
    /// returns a <see cref="ChatClientBuilder"/>.
    /// </summary>
    public static ChatClientBuilder AddKeyedPooledChatClient(
        this IServiceCollection services,
        object serviceKey,
        string poolName,
        Func<IServiceProvider, ApiKey, IChatClient> clientFactory,
        Action<PooledChatClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);
        ArgumentNullException.ThrowIfNull(clientFactory);

        return services.AddKeyedChatClient(serviceKey, provider =>
        {
            var options = new PooledChatClientOptions();
            configure?.Invoke(options);

            var pool = provider.GetRequiredService<IKeyPoolProvider>().Get(poolName);
            return new PooledChatClient(pool, key => clientFactory(provider, key), options);
        });
    }

    /// <summary>
    /// Registers an <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> backed by the named
    /// <see cref="IKeyPool"/>.
    /// </summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> AddPooledEmbeddingGenerator<TInput, TEmbedding>(
        this IServiceCollection services,
        string poolName,
        Func<IServiceProvider, ApiKey, IEmbeddingGenerator<TInput, TEmbedding>> generatorFactory,
        Action<PooledChatClientOptions>? configure = null)
        where TEmbedding : Embedding
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);
        ArgumentNullException.ThrowIfNull(generatorFactory);

        return services.AddEmbeddingGenerator(provider =>
        {
            var options = new PooledChatClientOptions();
            configure?.Invoke(options);

            var pool = provider.GetRequiredService<IKeyPoolProvider>().Get(poolName);
            return new PooledEmbeddingGenerator<TInput, TEmbedding>(pool, key => generatorFactory(provider, key), options);
        });
    }
}
