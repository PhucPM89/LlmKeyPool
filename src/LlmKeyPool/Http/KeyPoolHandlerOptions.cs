namespace LlmKeyPool.Http;

/// <summary>
/// Settings for the message handler that injects pooled keys.
/// </summary>
public sealed class KeyPoolHandlerOptions
{
    private int _maxKeyAttempts = 3;
    private int _maxErrorBodyBytes = 32 * 1024;
    private KeyPlacement _placement = KeyPlacement.BearerToken();

    /// <summary>Where the key goes on the request. Defaults to an <c>Authorization: Bearer</c> header.</summary>
    public KeyPlacement Placement
    {
        get => _placement;
        set => _placement = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// How many keys one request may try. Set to 1 to inject a key without ever rotating.
    /// </summary>
    /// <remarks>
    /// Above 1 the request body is buffered so it can be replayed on the next key. That is fine
    /// for the JSON payloads these APIs take, but it does mean a streaming request body is read
    /// into memory.
    /// </remarks>
    public int MaxKeyAttempts
    {
        get => _maxKeyAttempts;
        set => _maxKeyAttempts = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxKeyAttempts must be positive.");
    }

    /// <summary>How long a request may wait for a cooling key. Defaults to the pool's setting.</summary>
    public TimeSpan? MaxWait { get; set; }

    /// <summary>
    /// How much of an error response to read for classification.
    /// </summary>
    /// <remarks>
    /// The body is worth reading because several providers name the exhausted quota dimension
    /// only in the error text. It is buffered, so the caller can still read the response.
    /// </remarks>
    public int MaxErrorBodyBytes
    {
        get => _maxErrorBodyBytes;
        set => _maxErrorBodyBytes = value >= 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxErrorBodyBytes cannot be negative.");
    }
}
