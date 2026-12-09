using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LlmKeyPool.DependencyInjection;

/// <summary>
/// Resolves named pools.
/// </summary>
public interface IKeyPoolProvider
{
    /// <summary>Names of every registered pool.</summary>
    IReadOnlyCollection<string> Names { get; }

    /// <summary>Gets a pool by name.</summary>
    /// <exception cref="InvalidOperationException">No pool is registered under that name.</exception>
    IKeyPool Get(string name);

    /// <summary>Gets a pool by name, if it is registered.</summary>
    bool TryGet(string name, out IKeyPool pool);
}

/// <summary>
/// Registers <see cref="IKeyPool"/> instances in a service collection.
/// </summary>
public static class KeyPoolServiceCollectionExtensions
{
    /// <summary>
    /// Registers a named key pool. Resolve it through <see cref="IKeyPoolProvider"/>, or inject it
    /// directly with <c>[FromKeyedServices("name")] IKeyPool</c>.
    /// </summary>
    public static IServiceCollection AddLlmKeyPool(
        this IServiceCollection services,
        string name,
        Action<KeyPoolOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions();
        services.Configure(name, configure);
        services.AddSingleton(new KeyPoolRegistration(name));
        services.TryAddSingleton<IKeyPoolProvider, KeyPoolProvider>();

        services.TryAddKeyedSingleton<IKeyPool>(name, static (provider, key) =>
            provider.GetRequiredService<IKeyPoolProvider>().Get((string)key!));

        return services;
    }

    /// <summary>Marker recording that a pool name was registered.</summary>
    internal sealed record KeyPoolRegistration(string Name);

    private sealed class KeyPoolProvider : IKeyPoolProvider, IDisposable
    {
        private readonly Dictionary<string, Lazy<IKeyPool>> _pools;

        public KeyPoolProvider(
            IEnumerable<KeyPoolRegistration> registrations,
            IOptionsMonitor<KeyPoolOptions> options,
            ILoggerFactory loggerFactory)
        {
            _pools = registrations
                .Select(registration => registration.Name)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(
                    name => name,
                    name => new Lazy<IKeyPool>(
                        () => new KeyPool(name, options.Get(name), loggerFactory.CreateLogger<KeyPool>()),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    StringComparer.Ordinal);
        }

        public IReadOnlyCollection<string> Names => _pools.Keys;

        public IKeyPool Get(string name) =>
            TryGet(name, out var pool)
                ? pool
                : throw new InvalidOperationException(
                    $"No key pool named '{name}' is registered. Known pools: {string.Join(", ", Names)}.");

        public bool TryGet(string name, out IKeyPool pool)
        {
            if (name is not null && _pools.TryGetValue(name, out var lazy))
            {
                pool = lazy.Value;
                return true;
            }

            pool = null!;
            return false;
        }

        public void Dispose()
        {
            foreach (var lazy in _pools.Values)
            {
                if (lazy.IsValueCreated && lazy.Value is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }
}
