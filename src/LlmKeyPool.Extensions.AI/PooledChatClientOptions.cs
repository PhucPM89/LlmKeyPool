using Microsoft.Extensions.AI;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// Configuration for <see cref="PooledChatClient"/> and <see cref="PooledEmbeddingGenerator{TInput, TEmbedding}"/>.
/// </summary>
public sealed class PooledChatClientOptions
{
    private int _maxKeyAttempts = 3;

    /// <summary>Maximum distinct credentials one call may attempt before failing. Defaults to 3.</summary>
    public int MaxKeyAttempts
    {
        get => _maxKeyAttempts;
        set => _maxKeyAttempts = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxKeyAttempts must be positive.");
    }

    /// <summary>Optional wait budget when all matching keys are cooling.</summary>
    public TimeSpan? MaxWait { get; set; }

    /// <summary>Optional wait budget when all matching keys are at their concurrency limit.</summary>
    public TimeSpan? MaxSlotWait { get; set; }

    /// <summary>Restricts key selection to credentials carrying this tag (<c>name</c> or <c>name=value</c>).</summary>
    public string? RequireTag { get; set; }

    /// <summary>
    /// When <see langword="true"/> (default), passes <see cref="ChatOptions.ModelId"/> as
    /// <see cref="RentOptions.Scope"/> so a rate limit on one model does not cool other models on
    /// the same credential.
    /// </summary>
    public bool UseModelAsScope { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), derives <see cref="RentOptions.AffinityKey"/> from
    /// <see cref="ChatOptions.ConversationId"/> or a stable hash of leading system messages and
    /// tool names, keeping repeated agent turns on the same credential for prompt-cache locality.
    /// </summary>
    public bool DerivePromptCacheAffinity { get; set; } = true;

    /// <summary>
    /// Optional callback to build or override <see cref="RentOptions"/> for each chat call (for
    /// example to set tenant tags or custom affinity keys).
    /// </summary>
    public Func<IEnumerable<ChatMessage>, ChatOptions?, RentOptions?>? ConfigureRent { get; set; }

    /// <summary>
    /// Optional custom classifier for provider SDK exceptions. Return <see langword="null"/> to
    /// fall back to the built-in status-code extractor and pool failure policy.
    /// </summary>
    public Func<Exception, IKeyLease, KeyVerdict?>? ClassifyException { get; set; }
}
