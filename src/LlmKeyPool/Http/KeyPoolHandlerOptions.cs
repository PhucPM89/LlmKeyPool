namespace LlmKeyPool.Http;

/// <summary>
/// Settings for the message handler that injects pooled keys.
/// </summary>
public sealed class KeyPoolHandlerOptions
{
    private int _maxKeyAttempts = 3;
    private int _maxErrorBodyBytes = 32 * 1024;
    private int _maxBufferedRequestBodyBytes = 10 * 1024 * 1024;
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

    /// <summary>
    /// Request option key for passing per-request <see cref="RentOptions"/> (such as
    /// <see cref="RentOptions.AffinityKey"/> or <see cref="RentOptions.RequireTag"/>) on an
    /// <see cref="HttpRequestMessage"/>.
    /// </summary>
    public static HttpRequestOptionsKey<RentOptions> RentOptionsKey { get; } = new("LlmKeyPool.RentOptions");

    /// <summary>How long a request may wait for a cooling key. Defaults to the pool's setting.</summary>
    public TimeSpan? MaxWait { get; set; }

    /// <summary>Restricts key selection to keys carrying this tag (<c>name</c> or <c>name=value</c>).</summary>
    public string? RequireTag { get; set; }

    /// <summary>
    /// Optional quota scope (such as a model name) applied to every request sent through this
    /// handler unless overridden via <see cref="RentOptionsKey"/>.
    /// </summary>
    public string? Scope { get; set; }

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

    /// <summary>
    /// Maximum request body size (in bytes) buffered into memory for key rotation replay.
    /// Requests whose known <c>Content-Length</c> exceeds this ceiling bypass buffering and run on
    /// a single key attempt instead of risking Large Object Heap exhaustion. Defaults to 10 MiB.
    /// </summary>
    public int MaxBufferedRequestBodyBytes
    {
        get => _maxBufferedRequestBodyBytes;
        set => _maxBufferedRequestBodyBytes = value >= 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxBufferedRequestBodyBytes cannot be negative.");
    }
}
