using System.Net;
using System.Runtime.CompilerServices;
using LlmKeyPool.DependencyInjection;
using LlmKeyPool.Policies;
using LlmKeyPool.Selection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Extensions.AI.Tests;

public class PooledChatClientTests
{
    private static readonly DateTimeOffset Start = new(2026, 6, 15, 5, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetResponseAsync_rotates_on_sdk_rate_limit_caches_clients_and_tracks_tokens()
    {
        var pool = BuildPool(keyCount: 2);
        var createdCount = 0;
        var disposedCount = 0;
        var calls = 0;

        using var chat = new PooledChatClient(pool, key =>
        {
            Interlocked.Increment(ref createdCount);
            return new StubChatClient(
                key,
                onGetResponse: (_, _, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        throw new FakeSdkException(429, "Rate limit reached: requests per minute");
                    }

                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"ok:{key.Id}"))
                    {
                        Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 60, TotalTokenCount = 100 },
                    });
                },
                onDispose: () => Interlocked.Increment(ref disposedCount));
        });

        var first = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.StartsWith("ok:", first.Text, StringComparison.Ordinal);

        // Second call reuses the cached healthy client without calling clientFactory again.
        var second = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi again")]);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(2, createdCount);

        var states = pool.Inspect();
        Assert.Single(states, s => s.Status == KeyStatus.Cooling);
        Assert.Equal(200, states.Single(s => s.Status == KeyStatus.Available).TokensUsed);

        chat.Dispose();
        Assert.Equal(2, disposedCount);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_rotates_before_first_token_holds_lease_and_counts_usage()
    {
        var time = new FakeTimeProvider(Start);
        var pool = BuildPool(keyCount: 2, time, o => o.MaxConcurrencyPerKey = 1);
        var attempt = 0;
        var seenInFlightDuringStream = 0;

        using var chat = new PooledChatClient(pool, key => new StubChatClient(
            key,
            onStream: async (_, _, ct) =>
            {
                await Task.Yield();
                if (Interlocked.Increment(ref attempt) == 1)
                {
                    throw new HttpRequestException("requests per minute exceeded", null, HttpStatusCode.TooManyRequests);
                }

                time.Advance(TimeSpan.FromMilliseconds(40));
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, "Hello "),
                    new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents =
                        [
                            new TextContent("world"),
                            new UsageContent(new UsageDetails { TotalTokenCount = 77 }),
                        ],
                    },
                ];
            }));

        var text = string.Empty;
        await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")]))
        {
            seenInFlightDuringStream = Math.Max(seenInFlightDuringStream, pool.Inspect().Sum(s => s.InFlight));
            text += update.Text;
        }

        Assert.Equal("Hello world", text);
        Assert.Equal(1, seenInFlightDuringStream);
        Assert.Equal(0, pool.Inspect().Sum(s => s.InFlight));
        Assert.Equal(77, pool.Inspect().Sum(s => s.TokensUsed));
        Assert.Single(pool.Inspect(), s => s.Status == KeyStatus.Cooling);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_records_mid_stream_failure_without_splicing_another_key()
    {
        var pool = BuildPool(keyCount: 2);

        using var chat = new PooledChatClient(pool, key => new MidStreamFailingChatClient());

        var received = new List<string>();
        await Assert.ThrowsAsync<FakeSdkException>(async () =>
        {
            await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
            {
                received.Add(update.Text);
            }
        });

        Assert.Single(received);
        Assert.Equal("partial", received[0]);
        Assert.Equal(0, pool.Inspect().Sum(s => s.InFlight));
        Assert.Equal(1, pool.Inspect().Sum(s => s.FailureCount));
    }

    [Fact]
    public async Task Prompt_cache_affinity_keeps_repeated_turns_with_same_system_prompt_on_same_key()
    {
        var pool = BuildPool(keyCount: 5, configure: o => o.Selector = KeySelectors.BoundedAffinity());
        var keysUsed = new List<string>();

        using var chat = new PooledChatClient(pool, key => new StubChatClient(
            key,
            onGetResponse: (_, _, _) =>
            {
                keysUsed.Add(key.Id);
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
            }));

        for (var turn = 0; turn < 5; turn++)
        {
            await chat.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "You are a strict compliance auditor."),
                new ChatMessage(ChatRole.User, $"Turn {turn}"),
            ]);
        }

        Assert.Single(keysUsed.Distinct());
    }

    [Fact]
    public async Task ModelId_is_used_as_quota_scope_so_cooling_one_model_leaves_others_available()
    {
        var pool = BuildPool(keyCount: 1);

        using var chat = new PooledChatClient(pool, key => new StubChatClient(
            key,
            onGetResponse: (_, opts, _) =>
            {
                if (opts?.ModelId == "gpt-4o")
                {
                    throw new FakeSdkException(429, "Quota exceeded: requests per day (RPD)");
                }

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "mini-ok")));
            }));

        await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = "gpt-4o" }));

        var mini = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ModelId = "gpt-4o-mini" });

        Assert.Equal("mini-ok", mini.Text);
    }

    [Fact]
    public async Task PooledEmbeddingGenerator_rotates_on_429_and_records_token_usage()
    {
        var pool = BuildPool(keyCount: 2);
        var attempts = 0;

        using var generator = new PooledEmbeddingGenerator<string, Embedding<float>>(
            pool,
            key => new StubEmbeddingGenerator(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new FakeSdkException(429, "requests per minute exceeded");
                }

                return new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 0.1f, 0.2f })])
                {
                    Usage = new UsageDetails { InputTokenCount = 32, TotalTokenCount = 32 },
                };
            }));

        var result = await generator.GenerateAsync(["hello world"]);

        Assert.Single(result);
        Assert.Equal(32, pool.Inspect().Sum(s => s.TokensUsed));
        Assert.Single(pool.Inspect(), s => s.Status == KeyStatus.Cooling);
    }

    [Fact]
    public async Task AddPooledChatClient_registers_pipeline_via_ChatClientBuilder()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLlmKeyPool("openai", o =>
        {
            o.AddKeys("sk-key-one-000000000000,sk-key-two-000000000000");
            o.Selector = KeySelectors.BoundedAffinity();
        });

        var middlewareInvoked = false;
        services.AddPooledChatClient("openai", (_, key) => new StubChatClient(
                key,
                onGetResponse: (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "di-ok")))))
            .Use(inner => new SpyChatClient(inner, () => middlewareInvoked = true));

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IChatClient>();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")]);

        Assert.Equal("di-ok", response.Text);
        Assert.True(middlewareInvoked);
    }

    [Fact]
    public async Task RateLimitTelemetryHandler_bridges_200_OK_headers_into_PooledChatClient_and_Instructions_derives_affinity()
    {
        var time = new FakeTimeProvider(Start);
        var pool = BuildPool(keyCount: 2, time, o => o.Selector = KeySelectors.BoundedAffinity());

        using var telemetryHandler = new RateLimitTelemetryHandler(time)
        {
            InnerHandler = new RateLimitHeaderStubHandler(),
        };
        using var http = new HttpClient(telemetryHandler) { BaseAddress = new Uri("https://api.openai.test") };

        using var chat = new PooledChatClient(pool, key => new StubChatClient(
            key,
            onGetResponse: async (_, _, ct) =>
            {
                using var resp = await http.GetAsync("/v1/chat/completions", ct);
                resp.EnsureSuccessStatusCode();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, key.Id));
            }));

        // First call uses ChatOptions.Instructions (standard MEAI system prompt) and gets remaining=0 header.
        var first = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions { Instructions = "System prompt for caching" });

        // Key 1 should now be proactively cooled without hitting 429 or recording a failure!
        var cooled = pool.Inspect().Single(s => s.KeyId == first.Text);
        Assert.Equal(KeyStatus.Cooling, cooled.Status);
        Assert.Equal(0, cooled.FailureCount);

        // DeriveAffinityKey recognizes ChatOptions.Instructions.
        Assert.NotNull(PooledChatClient.DeriveAffinityKey(
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions { Instructions = "System prompt for caching" }));
    }

    [Fact]
    public async Task RawResponse_content_body_is_extracted_from_sdk_exceptions_for_quota_classification()
    {
        var pool = BuildPool(keyCount: 1);

        using var chat = new PooledChatClient(pool, key => new StubChatClient(
            key,
            onGetResponse: (_, _, _) => throw new FakeRawResponseSdkException(
                429,
                "HTTP 429 (Too Many Requests)",
                "{\"error\":{\"message\":\"Quota exceeded: requests per day (RPD)\"}}")));

        await Assert.ThrowsAsync<KeyPoolExhaustedException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        var state = pool.Inspect()[0];
        Assert.Equal(KeyStatus.Cooling, state.Status);
        Assert.Equal(QuotaClass.RequestsPerDay, state.LastQuotaClass);
    }

    [Fact]
    public async Task UpdateKeys_endpoint_change_recreates_cached_client_and_PruneStaleClients_disposes_removed()
    {
        var options = new KeyPoolOptions { TimeProvider = new FakeTimeProvider(Start) };
        options.AddKey(new ApiKey("sk-key-one-000000000000000") { Endpoint = new Uri("https://eastus.example/") });
        options.AddKey(new ApiKey("sk-key-two-000000000000000") { Endpoint = new Uri("https://westus.example/") });
        using var pool = new KeyPool("reload", options);

        var endpointsSeen = new List<string?>();
        var disposed = new List<string>();
        using var chat = new PooledChatClient(pool, key =>
        {
            endpointsSeen.Add(key.Endpoint?.AbsoluteUri);
            return new StubChatClient(key, onDispose: () => disposed.Add(key.Id));
        });

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "1")]);
        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "2")]);

        // Hot-reload: move key 1 to Sweden Central and remove key 2.
        pool.UpdateKeys([
            new ApiKey("sk-key-one-000000000000000") { Endpoint = new Uri("https://sweden.example/") },
        ]);
        chat.PruneStaleClients();

        Assert.Contains(ApiKey.Fingerprint("sk-key-two-000000000000000"), disposed);

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "3")]);
        Assert.Contains("https://sweden.example/", endpointsSeen);
    }

    private sealed class FakeRawResponseSdkException(int status, string message, string body) : Exception(message)
    {
        public int Status { get; } = status;

        public FakeRawResponse GetRawResponse() => new(body);
    }

    private sealed class FakeRawResponse(string content)
    {
        public string Content { get; } = content;
    }

    private sealed class RateLimitHeaderStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            };
            response.Headers.Add("x-ratelimit-limit-requests", "100");
            response.Headers.Add("x-ratelimit-remaining-requests", "0");
            response.Headers.Add("x-ratelimit-reset-requests", "30s");
            return Task.FromResult(response);
        }
    }

    private static KeyPool BuildPool(
        int keyCount,
        FakeTimeProvider? time = null,
        Action<KeyPoolOptions>? configure = null)
    {
        var options = new KeyPoolOptions
        {
            TimeProvider = time ?? new FakeTimeProvider(Start),
            FailurePolicy = KeyFailurePolicies.Generic,
        };

        for (var i = 1; i <= keyCount; i++)
        {
            options.AddKey($"sk-test-key-{i:D2}-0000000000000000");
        }

        configure?.Invoke(options);
        return new KeyPool("meai-test", options);
    }

    private sealed class FakeSdkException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private sealed class StubChatClient(
        ApiKey key,
        Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>? onGetResponse = null,
        Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<IReadOnlyList<ChatResponseUpdate>>>? onStream = null,
        Action? onDispose = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            onGetResponse is not null
                ? onGetResponse(messages, options, cancellationToken)
                : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, key.Id)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var updates = onStream is not null
                ? await onStream(messages, options, cancellationToken)
                : [new ChatResponseUpdate(ChatRole.Assistant, key.Id)];

            foreach (var update in updates)
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => onDispose?.Invoke();
    }

    private sealed class MidStreamFailingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            throw new FakeSdkException(529, "overloaded_error");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class StubEmbeddingGenerator(Func<GeneratedEmbeddings<Embedding<float>>> generate)
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(generate());

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class SpyChatClient(IChatClient inner, Action onCall) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            onCall();
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
