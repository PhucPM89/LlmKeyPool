using System.Runtime.CompilerServices;
using LlmKeyPool;
using LlmKeyPool.DependencyInjection;
using LlmKeyPool.Extensions.AI;
using LlmKeyPool.Policies;
using LlmKeyPool.Selection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Offline sample showing Microsoft.Extensions.AI (IChatClient) wired to LlmKeyPool:
//   1. Multi-region Azure OpenAI PTU (Priority 0) + Pay-As-You-Go spillover (Priority 1)
//   2. Prompt-cache-aware Bounded-Load Rendezvous Hashing (keeps multi-turn agents on warm cache)
//   3. Streaming pre-commit failover, real TTFT recording, and automatic UsageDetails accounting
//   4. Per-model quota scope isolation (gpt-4o RPD does not block gpt-4o-mini on the same region)

var services = new ServiceCollection();
services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));

services.AddLlmKeyPool("azure-openai", pool =>
{
    pool.Provider = "openai";
    pool.FailurePolicy = KeyFailurePolicies.OpenAI;
    pool.Selector = KeySelectors.BoundedAffinity();
    pool.MaxConcurrencyPerKey = 4;
    pool.DefaultMaxSlotWait = TimeSpan.FromSeconds(2);

    pool.AddKey(new ApiKey("az-eastus-ptu-key-00000000000000")
    {
        Endpoint = new Uri("https://eastus.openai.azure.com/openai/deployments/gpt4o/"),
        Priority = 0,
    });
    pool.AddKey(new ApiKey("az-sweden-payg-key-0000000000000")
    {
        Endpoint = new Uri("https://swedencentral.openai.azure.com/openai/deployments/gpt4o/"),
        Priority = 1,
    });
});

var eastUsCalls = 0;

services
    .AddPooledChatClient("azure-openai", (_, key) => new SimulatedRegionalChatClient(key, () => Interlocked.Increment(ref eastUsCalls)))
    .Use(inner => new LoggingMiddleware(inner));

using var provider = services.BuildServiceProvider();
var chat = provider.GetRequiredService<IChatClient>();
var pool = provider.GetRequiredService<IKeyPoolProvider>().Get("azure-openai");

var systemPrompt = new ChatMessage(ChatRole.System, "You are a concise financial compliance assistant.");
var gpt4oOptions = new ChatOptions { ModelId = "gpt-4o", ConversationId = "agent-session-01" };

Console.WriteLine("=== 1. Multi-turn streaming on Primary PTU (East US) ===");
for (var turn = 1; turn <= 3; turn++)
{
    Console.Write($"Turn {turn}: ");
    await foreach (var update in chat.GetStreamingResponseAsync(
        [systemPrompt, new ChatMessage(ChatRole.User, $"Check clause #{turn}")],
        gpt4oOptions))
    {
        Console.Write(update.Text);
    }

    Console.WriteLine();
}

Console.WriteLine();
Console.WriteLine("=== 2. Per-model isolation: gpt-4o-mini still uses Primary East US ===");
var mini = await chat.GetResponseAsync(
    [systemPrompt, new ChatMessage(ChatRole.User, "Quick classification")],
    new ChatOptions { ModelId = "gpt-4o-mini" });
Console.WriteLine($"Mini response: {mini.Text}");

Console.WriteLine();
Console.WriteLine("=== 3. Pool inspection (secret-free fingerprints + scoped cooldowns) ===");
foreach (var state in pool.Inspect())
{
    var scopes = state.ScopedCooldowns.Count == 0
        ? "-"
        : string.Join(", ", state.ScopedCooldowns.Keys);
    Console.WriteLine(
        $"{state.KeyId,-16} status={state.Status,-9} ok/err={state.SuccessCount}/{state.FailureCount,-3} tokens={state.TokensUsed,-5} cooledScopes=[{scopes}]");
}

sealed class SimulatedRegionalChatClient(ApiKey key, Func<int> nextEastUsCall) : IChatClient
{
    private readonly string _region = key.Endpoint?.Host.Split('.')[0] ?? "unknown";

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? "default";
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"[{_region}/{model}] classified OK"))
        {
            Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 20, TotalTokenCount = 60 },
        });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Simulate East US PTU exhausting gpt-4o quota on turn 3 -> triggers automatic pre-commit spillover to Sweden!
        if (_region == "eastus" && options?.ModelId == "gpt-4o" && nextEastUsCall() >= 3)
        {
            throw new SimulatedRateLimitException(429, "Quota exceeded: requests per minute (RPM). Please retry in 30s.");
        }

        await Task.Delay(15, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, $"[{_region}] ");
        await Task.Delay(10, cancellationToken);
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new TextContent("Clause compliant."),
                new UsageContent(new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30, TotalTokenCount = 150 }),
            ],
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}

sealed class SimulatedRateLimitException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

sealed class LoggingMiddleware(IChatClient inner) : DelegatingChatClient(inner);
