namespace LlmKeyPool;

/// <summary>
/// Optional client-side rate and token caps enforced locally on a credential before handing it
/// out. Protects header-blind providers (such as Google Gemini) from predictable 429s and guards
/// against runaway agent token burn.
/// </summary>
public sealed record KeyBudget
{
    private readonly int? _requestsPerMinute;
    private readonly long? _tokensPerMinute;
    private readonly long? _tokensPerDay;

    /// <summary>Maximum requests allowed per UTC minute window on this key.</summary>
    public int? RequestsPerMinute
    {
        get => _requestsPerMinute;
        init => _requestsPerMinute = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "RequestsPerMinute must be positive.");
    }

    /// <summary>Maximum reported tokens allowed per UTC minute window on this key.</summary>
    public long? TokensPerMinute
    {
        get => _tokensPerMinute;
        init => _tokensPerMinute = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "TokensPerMinute must be positive.");
    }

    /// <summary>Maximum reported tokens allowed per UTC day window on this key.</summary>
    public long? TokensPerDay
    {
        get => _tokensPerDay;
        init => _tokensPerDay = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "TokensPerDay must be positive.");
    }
}
