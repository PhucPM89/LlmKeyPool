namespace LlmKeyPool;

/// <summary>Whether a key may currently be handed out.</summary>
public enum KeyStatus
{
    /// <summary>Usable right now.</summary>
    Available,

    /// <summary>Temporarily locked out until <see cref="KeyState.CooldownUntil"/>.</summary>
    Cooling,

    /// <summary>Permanently withdrawn — an invalid credential or a spent account.</summary>
    Disabled,
}

/// <summary>
/// Which budget the provider said was exhausted. The dimension matters: a per-minute limit
/// clears in seconds, a per-day limit may not clear until the provider's next reset.
/// </summary>
public enum QuotaClass
{
    /// <summary>No quota was involved.</summary>
    None,

    /// <summary>Requests per minute.</summary>
    RequestsPerMinute,

    /// <summary>Tokens per minute.</summary>
    TokensPerMinute,

    /// <summary>Requests per day.</summary>
    RequestsPerDay,

    /// <summary>Tokens per day.</summary>
    TokensPerDay,

    /// <summary>Too many simultaneous requests on one credential.</summary>
    Concurrency,

    /// <summary>The credential was rejected outright.</summary>
    Auth,

    /// <summary>Credits or billing exhausted — no amount of waiting helps.</summary>
    Billing,

    /// <summary>Rate limited, but the provider did not say along which dimension.</summary>
    Unknown,
}

/// <summary>What the pool should do with a key after an attempt.</summary>
public enum KeyOutcome
{
    /// <summary>The call succeeded.</summary>
    Success,

    /// <summary>Rate limited. Cool the key down and rotate.</summary>
    RateLimited,

    /// <summary>A budget is spent. Cool the key down for a long window and rotate.</summary>
    QuotaExhausted,

    /// <summary>The credential is bad. Disable it.</summary>
    Unauthorized,

    /// <summary>The provider refused the content. Rotating keys will not help this key's health.</summary>
    ContentPolicy,

    /// <summary>A transient fault unrelated to the credential. Rotate without penalising the key.</summary>
    Transient,

    /// <summary>The caller's request is wrong. Do not burn keys retrying it.</summary>
    Fatal,
}
