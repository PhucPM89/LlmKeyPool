using LlmKeyPool.DependencyInjection;
using LlmKeyPool.Policies;
using Microsoft.Extensions.DependencyInjection;

namespace LlmKeyPool.Tests;

public class DependencyInjectionTests
{
    [Fact]
    public void A_registered_pool_resolves_by_name()
    {
        using var provider = BuildProvider();

        var pool = provider.GetRequiredService<IKeyPoolProvider>().Get("gemini");

        Assert.Equal("gemini", pool.Name);
        Assert.Equal(3, pool.Inspect().Count);
    }

    [Fact]
    public void A_registered_pool_resolves_as_a_keyed_service()
    {
        using var provider = BuildProvider();

        Assert.Same(
            provider.GetRequiredService<IKeyPoolProvider>().Get("gemini"),
            provider.GetRequiredKeyedService<IKeyPool>("gemini"));
    }

    [Fact]
    public void Several_pools_coexist_with_their_own_configuration()
    {
        using var provider = BuildProvider();
        var pools = provider.GetRequiredService<IKeyPoolProvider>();

        Assert.Equal(3, pools.Get("gemini").Inspect().Count);
        Assert.Single(pools.Get("openai").Inspect());
        Assert.Equal(["gemini", "openai"], pools.Names.OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void A_pool_is_created_once_and_reused()
    {
        using var provider = BuildProvider();
        var pools = provider.GetRequiredService<IKeyPoolProvider>();

        Assert.Same(pools.Get("gemini"), pools.Get("gemini"));
    }

    [Fact]
    public void Asking_for_an_unregistered_pool_names_the_ones_that_exist()
    {
        using var provider = BuildProvider();
        var pools = provider.GetRequiredService<IKeyPoolProvider>();

        var error = Assert.Throws<InvalidOperationException>(() => pools.Get("groq"));

        Assert.Contains("groq", error.Message, StringComparison.Ordinal);
        Assert.Contains("gemini", error.Message, StringComparison.Ordinal);
        Assert.False(pools.TryGet("groq", out _));
    }

    [Fact]
    public async Task Disposing_the_service_provider_disposes_created_pools()
    {
        var provider = BuildProvider();
        var pool = provider.GetRequiredService<IKeyPoolProvider>().Get("gemini");

        provider.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await pool.RentAsync());
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddLlmKeyPool("gemini", options =>
        {
            options.Provider = "gemini";
            options.FailurePolicy = KeyFailurePolicies.Gemini;
            options.AddKeys("key-one-value-000000,key-two-value-000000\nkey-three-value-000000");
        });

        services.AddLlmKeyPool("openai", options =>
        {
            options.Provider = "openai";
            options.FailurePolicy = KeyFailurePolicies.OpenAI;
            options.AddKey("sk-openai-value-000000000000");
        });

        return services.BuildServiceProvider();
    }
}
