using LlmKeyPool.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace LlmKeyPool.Http;

/// <summary>
/// Attaches a key pool to a named or typed <see cref="HttpClient"/>.
/// </summary>
public static class HttpClientBuilderExtensions
{
    /// <summary>
    /// Injects a key from the pool named <paramref name="poolName"/> into every request this
    /// client sends, rotating onto another key when the provider blames the credential.
    /// </summary>
    /// <remarks>
    /// Register the handler before any Polly handler so that retries happen inside a single key
    /// attempt. Rotation is the outer loop; backoff is the inner one.
    /// </remarks>
    public static IHttpClientBuilder AddLlmKeyPool(
        this IHttpClientBuilder builder,
        string poolName,
        Action<KeyPoolHandlerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);

        return builder.AddHttpMessageHandler(provider =>
        {
            var options = new KeyPoolHandlerOptions();
            configure?.Invoke(options);

            var pool = provider.GetRequiredService<IKeyPoolProvider>().Get(poolName);
            return new KeyPoolHandler(pool, options);
        });
    }
}
