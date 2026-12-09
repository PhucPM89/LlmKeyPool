namespace LlmKeyPool.Redis;

/// <summary>
/// Configuration for <see cref="RedisKeyPoolCoordinator"/>.
/// </summary>
public sealed class RedisKeyPoolCoordinatorOptions
{
    private string _keyPrefix = "llmkeypool";
    private TimeSpan _stateTtl = TimeSpan.FromDays(7);
    private TimeSpan _antiEntropyInterval = TimeSpan.FromSeconds(30);

    /// <summary>Prefix for Redis hash keys and Pub/Sub channels. Defaults to <c>"llmkeypool"</c>.</summary>
    public string KeyPrefix
    {
        get => _keyPrefix;
        set => _keyPrefix = !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new ArgumentException("KeyPrefix cannot be empty.", nameof(value));
    }

    /// <summary>Redis database index. Defaults to <c>-1</c> (connection default).</summary>
    public int Database { get; set; } = -1;

    /// <summary>
    /// Expiration applied to the per-pool Redis state hash whenever a mutation lands. Defaults to 7 days.
    /// </summary>
    public TimeSpan StateTtl
    {
        get => _stateTtl;
        set => _stateTtl = value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "StateTtl must be positive.");
    }

    /// <summary>
    /// Interval for background anti-entropy pulls that heal missed Pub/Sub messages after network
    /// blips. Set to <see cref="TimeSpan.Zero"/> to disable periodic reconciliation. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan AntiEntropyInterval
    {
        get => _antiEntropyInterval;
        set => _antiEntropyInterval = value >= TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "AntiEntropyInterval cannot be negative.");
    }
}
