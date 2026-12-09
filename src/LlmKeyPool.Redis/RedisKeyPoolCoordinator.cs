using System.Text.Json;
using System.Text.Json.Serialization;
using LlmKeyPool.Coordination;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace LlmKeyPool.Redis;

/// <summary>
/// Hybrid local-first CRDT cluster coordinator backed by Redis.
/// </summary>
/// <remarks>
/// <para>
/// Hot-path <see cref="IKeyPool.RentAsync"/> calls never touch Redis. Cooldowns, disables and
/// reinstates are merged atomically in Redis via a single Lua script (Max-Register for cooldowns,
/// LWW-Register for disable/reinstate), broadcast to sibling nodes over Pub/Sub, and reconciled
/// periodically via anti-entropy pulls. All Redis failures are fail-open so a Redis outage degrades
/// gracefully to local in-memory operation rather than taking the application down.
/// </para>
/// </remarks>
public sealed class RedisKeyPoolCoordinator : IKeyPoolCoordinator, IDisposable
{
    // Atomic CRDT merge + conditional Pub/Sub broadcast in a single round-trip.
    // Timestamps are compared as zero-padded 20-digit decimal strings rather than Lua 5.1
    // numbers (IEEE 754 double has only 53 bits of precision and silently truncates 60-bit .NET
    // UtcTicks!).
    // KEYS[1] = state hash key
    // ARGV[1] = monotonic ticks field (cooldown expiry or LWW timestamp)
    // ARGV[2] = JSON payload field
    // ARGV[3] = incoming zero-padded 20-digit ticks
    // ARGV[4] = serialized KeyPoolMutation JSON
    // ARGV[5] = hash TTL in seconds
    // ARGV[6] = Pub/Sub channel name
    // ARGV[7] = '1' when this is a Reinstate (clears stale cooldown fields for the key prefix)
    // ARGV[8] = keyId prefix to clear when ARGV[7] == '1'
    internal const string MergeAndPublishLua = """
        local current = redis.call('HGET', KEYS[1], ARGV[1]) or ''
        local incoming = ARGV[3]
        if current == '' or incoming >= current then
            redis.call('HSET', KEYS[1], ARGV[1], incoming, ARGV[2], ARGV[4])
            if ARGV[7] == '1' then
                local prefixCd = 'cd:' .. ARGV[8]
                local prefixCdt = 'cdt:' .. ARGV[8]
                local fields = redis.call('HKEYS', KEYS[1])
                for i = 1, #fields do
                    local f = fields[i]
                    if f == prefixCd or f == prefixCdt or
                       string.sub(f, 1, #prefixCd + 1) == (prefixCd .. ':') or
                       string.sub(f, 1, #prefixCdt + 1) == (prefixCdt .. ':') then
                        redis.call('HDEL', KEYS[1], f)
                    end
                end
            end
            redis.call('EXPIRE', KEYS[1], tonumber(ARGV[5]))
            redis.call('PUBLISH', ARGV[6], ARGV[4])
            return 1
        end
        return 0
        """;

    private const string CooldownPayloadPrefix = "cd:";
    private const string CooldownTicksPrefix = "cdt:";
    private const string StatusPayloadPrefix = "st:";
    private const string StatusTicksPrefix = "stt:";

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisKeyPoolCoordinatorOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private int _disposed;

    /// <summary>Creates a Redis cluster coordinator over an existing <see cref="IConnectionMultiplexer"/>.</summary>
    public RedisKeyPoolCoordinator(
        IConnectionMultiplexer redis,
        RedisKeyPoolCoordinatorOptions? options = null,
        ILogger<RedisKeyPoolCoordinator>? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(redis);

        _redis = redis;
        _options = options ?? new RedisKeyPoolCoordinatorOptions();
        _logger = logger ?? NullLogger<RedisKeyPoolCoordinator>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(KeyPoolMutation mutation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var (ticksField, payloadField, registerTicks) = ResolveFields(mutation);
        var paddedTicks = FormatComparableTicks(registerTicks);
        var payloadJson = JsonSerializer.Serialize(mutation, RedisCoordinatorJsonContext.Default.KeyPoolMutation);
        var hashKey = StateHashKey(mutation.PoolName);
        var channel = EventChannelName(mutation.PoolName);
        var ttlSeconds = Math.Max(60, (long)Math.Ceiling(_options.StateTtl.TotalSeconds));
        var isReinstate = mutation.Kind == KeyMutationKind.Reinstate ? "1" : "0";

        try
        {
            var db = _redis.GetDatabase(_options.Database);
            await db.ScriptEvaluateAsync(
                MergeAndPublishLua,
                keys: [hashKey],
                values: [ticksField, payloadField, paddedTicks, payloadJson, ttlSeconds.ToString(), channel, isReinstate, mutation.KeyId])
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Redis coordinator could not publish mutation for pool '{Pool}' key {KeyId}; failing open.",
                mutation.PoolName,
                mutation.KeyId);
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(string poolName, Action<KeyPoolMutation> onRemoteMutation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);
        ArgumentNullException.ThrowIfNull(onRemoteMutation);

        var channel = RedisChannel.Literal(EventChannelName(poolName));
        var subscriber = _redis.GetSubscriber();

        Action<RedisChannel, RedisValue> handler = (_, value) =>
        {
            if (value.IsNullOrEmpty)
            {
                return;
            }

            try
            {
                var mutation = JsonSerializer.Deserialize(
                    (string)value!,
                    RedisCoordinatorJsonContext.Default.KeyPoolMutation);

                if (mutation is not null)
                {
                    onRemoteMutation(mutation);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Redis coordinator ignored malformed event on pool '{Pool}'.", poolName);
            }
        };

        try
        {
            subscriber.Subscribe(channel, handler);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Redis coordinator could not subscribe to pool '{Pool}'; continuing locally.", poolName);
        }

        return new Subscription(this, subscriber, channel, handler, poolName, onRemoteMutation, _options.AntiEntropyInterval);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<KeyPoolMutation>> FetchAllAsync(
        string poolName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return [];
        }

        try
        {
            var db = _redis.GetDatabase(_options.Database);
            var entries = await db.HashGetAllAsync(StateHashKey(poolName)).ConfigureAwait(false);
            if (entries.Length == 0)
            {
                return [];
            }

            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var results = new List<KeyPoolMutation>(entries.Length / 2);
            foreach (var entry in entries)
            {
                var name = (string?)entry.Name;
                if (name is null ||
                    (!name.StartsWith(CooldownPayloadPrefix, StringComparison.Ordinal) &&
                     !name.StartsWith(StatusPayloadPrefix, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (entry.Value.IsNullOrEmpty)
                {
                    continue;
                }

                try
                {
                    var mutation = JsonSerializer.Deserialize(
                        (string)entry.Value!,
                        RedisCoordinatorJsonContext.Default.KeyPoolMutation);

                    if (mutation is null)
                    {
                        continue;
                    }

                    // Skip expired cooldowns so anti-entropy never replays stale locks.
                    if (mutation.Kind == KeyMutationKind.Cooldown && mutation.CooldownUntilTicks <= nowTicks)
                    {
                        continue;
                    }

                    results.Add(mutation);
                }
                catch (JsonException exception)
                {
                    _logger.LogWarning(exception, "Redis coordinator skipped malformed hash entry '{Field}'.", name);
                }
            }

            // Apply status (Reinstate/Disable) mutations before cooldowns so epoch barriers
            // reject any older cooldowns regardless of Redis hash iteration order.
            results.Sort(static (a, b) =>
            {
                var aIsStatus = a.Kind != KeyMutationKind.Cooldown ? 0 : 1;
                var bIsStatus = b.Kind != KeyMutationKind.Cooldown ? 0 : 1;
                var byKind = aIsStatus.CompareTo(bIsStatus);
                return byKind != 0 ? byKind : a.TimestampTicks.CompareTo(b.TimestampTicks);
            });

            return results;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Redis coordinator could not fetch cluster state for pool '{Pool}'; failing open.",
                poolName);
            return [];
        }
    }

    /// <inheritdoc />
    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    internal string StateHashKey(string poolName) => $"{_options.KeyPrefix}:{poolName}:state";

    internal string EventChannelName(string poolName) => $"{_options.KeyPrefix}:{poolName}:events";

    internal static string FormatComparableTicks(long ticks) =>
        Math.Max(0, ticks).ToString("D20", System.Globalization.CultureInfo.InvariantCulture);

    internal static (string TicksField, string PayloadField, long RegisterTicks) ResolveFields(KeyPoolMutation mutation)
    {
        if (mutation.Kind == KeyMutationKind.Cooldown)
        {
            var suffix = string.IsNullOrWhiteSpace(mutation.Scope)
                ? mutation.KeyId
                : $"{mutation.KeyId}:{mutation.Scope.ToLowerInvariant()}";

            return (
                CooldownTicksPrefix + suffix,
                CooldownPayloadPrefix + suffix,
                mutation.CooldownUntilTicks);
        }

        return (
            StatusTicksPrefix + mutation.KeyId,
            StatusPayloadPrefix + mutation.KeyId,
            mutation.TimestampTicks);
    }

    private sealed class Subscription : IDisposable
    {
        private readonly RedisKeyPoolCoordinator _owner;
        private readonly ISubscriber _subscriber;
        private readonly RedisChannel _channel;
        private readonly Action<RedisChannel, RedisValue> _handler;
        private readonly CancellationTokenSource? _antiEntropyCts;
        private int _disposed;

        internal Subscription(
            RedisKeyPoolCoordinator owner,
            ISubscriber subscriber,
            RedisChannel channel,
            Action<RedisChannel, RedisValue> handler,
            string poolName,
            Action<KeyPoolMutation> onRemoteMutation,
            TimeSpan antiEntropyInterval)
        {
            _owner = owner;
            _subscriber = subscriber;
            _channel = channel;
            _handler = handler;

            if (antiEntropyInterval > TimeSpan.Zero)
            {
                _antiEntropyCts = new CancellationTokenSource();
                _ = RunAntiEntropyAsync(poolName, onRemoteMutation, antiEntropyInterval, _antiEntropyCts.Token);
            }
        }

        private async Task RunAntiEntropyAsync(
            string poolName,
            Action<KeyPoolMutation> onRemoteMutation,
            TimeSpan interval,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(interval, _owner._timeProvider, cancellationToken).ConfigureAwait(false);
                    var mutations = await _owner.FetchAllAsync(poolName, cancellationToken).ConfigureAwait(false);
                    foreach (var mutation in mutations)
                    {
                        onRemoteMutation(mutation);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch (Exception exception)
            {
                _owner._logger.LogWarning(exception, "Redis anti-entropy loop stopped for pool '{Pool}'.", poolName);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _antiEntropyCts?.Cancel();
            _antiEntropyCts?.Dispose();

            try
            {
                _subscriber.Unsubscribe(_channel, _handler);
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }
        }
    }
}

/// <summary>
/// Source-generated JSON serialization for <see cref="KeyPoolMutation"/> so Redis coordination
/// remains 100% Native AOT and trim-safe.
/// </summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KeyPoolMutation))]
internal sealed partial class RedisCoordinatorJsonContext : JsonSerializerContext;
