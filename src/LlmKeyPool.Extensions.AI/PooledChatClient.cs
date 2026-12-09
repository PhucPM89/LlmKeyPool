using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// An <see cref="IChatClient"/> backed by an <see cref="IKeyPool"/>: caches one underlying
/// <see cref="IChatClient"/> per credential/endpoint, rotates on quota/auth/transient faults, holds
/// concurrency leases across streaming responses, records true TTFT on first content arrival,
/// extracts token usage and passive rate-limit telemetry, and derives prompt-cache affinity keys
/// automatically.
/// </summary>
public sealed class PooledChatClient : IChatClient
{
    private readonly IKeyPool _pool;
    private readonly Func<ApiKey, IChatClient> _clientFactory;
    private readonly PooledChatClientOptions _options;
    private readonly ConcurrentDictionary<string, CachedClient> _clients = new(StringComparer.Ordinal);
    private readonly ChatClientMetadata _metadata;
    private int _disposed;

    /// <summary>Creates a pooled chat client.</summary>
    /// <param name="pool">The key pool supplying credentials.</param>
    /// <param name="clientFactory">
    /// Factory invoked per credential <see cref="ApiKey.Id"/> (and recreated if
    /// <see cref="ApiKey.Endpoint"/> changes via hot-reload) to build its underlying
    /// <see cref="IChatClient"/>.
    /// </param>
    /// <param name="options">Optional routing and retry configuration.</param>
    public PooledChatClient(
        IKeyPool pool,
        Func<ApiKey, IChatClient> clientFactory,
        PooledChatClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(clientFactory);

        _pool = pool;
        _clientFactory = clientFactory;
        _options = options ?? new PooledChatClientOptions();
        _metadata = new ChatClientMetadata(nameof(PooledChatClient));
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var baseRent = BuildRentOptions(materialized, options);
        var maxAttempts = _options.MaxKeyAttempts;
        var tried = new List<string>(maxAttempts);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            IKeyLease lease;
            try
            {
                var scoped = baseRent with { Exclude = Combine(baseRent.Exclude, tried) };
                lease = await _pool.RentAsync(scoped, cancellationToken).ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastError is not null)
            {
                break;
            }

            await using (lease.ConfigureAwait(false))
            {
                tried.Add(lease.Key.Id);
                var client = GetOrCreateClient(lease.Key);

                using var telemetry = RateLimitTelemetryHandler.BeginCapture();
                try
                {
                    var response = await client
                        .GetResponseAsync(materialized, options, cancellationToken)
                        .ConfigureAwait(false);

                    lease.ReportSuccess(ExtractTokens(response.Usage), telemetry.Feedback);
                    return response;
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
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var baseRent = BuildRentOptions(materialized, options);
        var maxAttempts = _options.MaxKeyAttempts;
        var tried = new List<string>(maxAttempts);
        Exception? lastError = null;

        IKeyLease? activeLease = null;
        IAsyncEnumerator<ChatResponseUpdate>? activeEnumerator = null;
        ChatResponseUpdate? firstUpdate = null;
        RateLimitFeedback? capturedFeedback = null;
        var firstContentRecorded = false;

        // Pre-commit rotation loop: retry across keys until the first streaming update arrives.
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            IKeyLease lease;
            try
            {
                var scoped = baseRent with { Exclude = Combine(baseRent.Exclude, tried) };
                lease = await _pool.RentAsync(scoped, cancellationToken).ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastError is not null)
            {
                break;
            }

            tried.Add(lease.Key.Id);
            var client = GetOrCreateClient(lease.Key);
            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;

            using var telemetry = RateLimitTelemetryHandler.BeginCapture();
            try
            {
                enumerator = client
                    .GetStreamingResponseAsync(materialized, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);

                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    firstUpdate = enumerator.Current;
                    if (HasMeaningfulContent(firstUpdate))
                    {
                        lease.RecordFirstToken();
                        firstContentRecorded = true;
                    }

                    capturedFeedback = telemetry.Feedback;
                    activeLease = lease;
                    activeEnumerator = enumerator;
                    break;
                }

                // Empty stream completed cleanly.
                lease.ReportSuccess(0, telemetry.Feedback);
                await enumerator.DisposeAsync().ConfigureAwait(false);
                await lease.DisposeAsync().ConfigureAwait(false);
                yield break;
            }
            catch (OperationCanceledException)
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                await lease.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                lastError = exception;
                var verdict = ExceptionFailureExtractor.ReportFailure(lease, exception, _options.ClassifyException);

                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                await lease.DisposeAsync().ConfigureAwait(false);

                if (!verdict.ShouldRotate)
                {
                    ExceptionDispatchInfo.Capture(exception).Throw();
                }
            }
        }

        if (activeLease is null || activeEnumerator is null || firstUpdate is null)
        {
            throw new KeyPoolExhaustedException(
                _pool.Name,
                tried.Count,
                tried,
                $"Key pool '{_pool.Name}' exhausted after {tried.Count} key attempt(s).",
                lastError);
        }

        // Committed phase: hold the concurrency lease for the entire remainder of the stream.
        long totalTokens = 0;
        var completedNormally = false;
        try
        {
            totalTokens += ExtractStreamUpdateTokens(firstUpdate);
            yield return firstUpdate;

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await activeEnumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // Mid-stream failure: record health against the key, never splice onto another key.
                    ExceptionFailureExtractor.ReportFailure(activeLease, exception, _options.ClassifyException);
                    throw;
                }

                if (!hasNext)
                {
                    completedNormally = true;
                    break;
                }

                var update = activeEnumerator.Current;
                if (!firstContentRecorded && HasMeaningfulContent(update))
                {
                    activeLease.RecordFirstToken();
                    firstContentRecorded = true;
                }

                totalTokens += ExtractStreamUpdateTokens(update);
                yield return update;
            }

            if (completedNormally)
            {
                activeLease.ReportSuccess(totalTokens, capturedFeedback);
            }
        }
        finally
        {
            await activeEnumerator.DisposeAsync().ConfigureAwait(false);
            await activeLease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(ChatClientMetadata))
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

    /// <summary>
    /// Removes and disposes cached <see cref="IChatClient"/> instances whose credential is no
    /// longer present in the pool (for example after <see cref="KeyPool.UpdateKeys"/>).
    /// </summary>
    public void PruneStaleClients()
    {
        var activeIds = new HashSet<string>(_pool.Inspect().Select(state => state.KeyId), StringComparer.Ordinal);
        foreach (var (id, cached) in _clients)
        {
            if (!activeIds.Contains(id) && _clients.TryRemove(id, out var removed))
            {
                removed.Client.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var cached in _clients.Values)
        {
            cached.Client.Dispose();
        }

        _clients.Clear();
    }

    private IChatClient GetOrCreateClient(ApiKey key)
    {
        var endpoint = key.Endpoint?.AbsoluteUri;
        if (_clients.TryGetValue(key.Id, out var existing))
        {
            if (string.Equals(existing.Endpoint, endpoint, StringComparison.Ordinal))
            {
                return existing.Client;
            }

            // Endpoint changed via hot-reload: build a fresh client targeting the new endpoint.
            var replacement = new CachedClient(endpoint, _clientFactory(key));
            _clients[key.Id] = replacement;
            return replacement.Client;
        }

        var created = _clients.GetOrAdd(key.Id, _ => new CachedClient(endpoint, _clientFactory(key)));
        return created.Client;
    }

    private RentOptions BuildRentOptions(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var custom = _options.ConfigureRent?.Invoke(messages, options);

        var scope = custom?.Scope ?? (_options.UseModelAsScope ? options?.ModelId : null);
        var affinity = custom?.AffinityKey ?? (_options.DerivePromptCacheAffinity ? DeriveAffinityKey(messages, options) : null);

        return new RentOptions
        {
            RequireTag = custom?.RequireTag ?? _options.RequireTag,
            AffinityKey = affinity,
            Scope = scope,
            Exclude = custom?.Exclude,
            MaxWait = custom?.MaxWait ?? _options.MaxWait,
            MaxSlotWait = custom?.MaxSlotWait ?? _options.MaxSlotWait,
        };
    }

    /// <summary>
    /// Derives a deterministic prompt-cache affinity key: prefers
    /// <see cref="ChatOptions.ConversationId"/> when present, otherwise hashes
    /// <see cref="ChatOptions.Instructions"/>, leading system instructions, and tool names so
    /// multi-turn agents sharing a system prompt stay on the same warm credential.
    /// </summary>
    internal static string? DeriveAffinityKey(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        if (!string.IsNullOrWhiteSpace(options?.ConversationId))
        {
            return $"conv:{options.ConversationId}";
        }

        const ulong offsetBasis = 14695981039346656037ul;
        const ulong prime = 1099511628211ul;

        var hash = offsetBasis;
        var hasPrefix = false;

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            hasPrefix = true;
            HashString(ref hash, options.Instructions, prime);
            hash ^= 0x1dul;
            hash *= prime;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.System)
            {
                break;
            }

            var text = message.Text;
            if (!string.IsNullOrEmpty(text))
            {
                hasPrefix = true;
                HashString(ref hash, text, prime);
                hash ^= 0x1ful;
                hash *= prime;
            }
        }

        if (options?.Tools is { Count: > 0 } tools)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                if (!string.IsNullOrEmpty(tools[i].Name))
                {
                    hasPrefix = true;
                    HashString(ref hash, tools[i].Name, prime);
                    hash ^= 0x1eul;
                    hash *= prime;
                }
            }
        }

        return hasPrefix ? $"prefix:{hash:x16}" : null;
    }

    private static bool HasMeaningfulContent(ChatResponseUpdate update)
    {
        if (!string.IsNullOrEmpty(update.Text))
        {
            return true;
        }

        if (update.Contents is { Count: > 0 } contents)
        {
            for (var i = 0; i < contents.Count; i++)
            {
                var item = contents[i];
                if (item is TextContent text)
                {
                    if (!string.IsNullOrEmpty(text.Text))
                    {
                        return true;
                    }
                }
                else if (item is not UsageContent)
                {
                    // FunctionCallContent, DataContent, etc. count as first meaningful output.
                    return true;
                }
            }
        }

        return false;
    }

    private static void HashString(ref ulong hash, string value, ulong prime)
    {
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }
    }

    private static long ExtractTokens(UsageDetails? usage)
    {
        if (usage is null)
        {
            return 0;
        }

        if (usage.TotalTokenCount is > 0)
        {
            return usage.TotalTokenCount.Value;
        }

        return Math.Max(0, (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0));
    }

    private static long ExtractStreamUpdateTokens(ChatResponseUpdate update)
    {
        long tokens = 0;
        if (update.Contents is { Count: > 0 } contents)
        {
            for (var i = 0; i < contents.Count; i++)
            {
                if (contents[i] is UsageContent usage)
                {
                    tokens += ExtractTokens(usage.Details);
                }
            }
        }

        return tokens;
    }

    private static IReadOnlyCollection<string>? Combine(IReadOnlyCollection<string>? configured, List<string> tried)
    {
        if (tried.Count == 0)
        {
            return configured;
        }

        if (configured is not { Count: > 0 })
        {
            return tried;
        }

        return [.. configured, .. tried];
    }

    private sealed record CachedClient(string? Endpoint, IChatClient Client);
}
