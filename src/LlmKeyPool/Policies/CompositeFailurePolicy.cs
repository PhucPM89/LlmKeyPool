namespace LlmKeyPool.Policies;

/// <summary>
/// Dispatches to a per-provider policy based on <see cref="ApiKey.Provider"/>, so a single pool
/// can hold keys from several providers.
/// </summary>
public sealed class CompositeFailurePolicy : IKeyFailurePolicy
{
    private readonly Dictionary<string, IKeyFailurePolicy> _byProvider;
    private readonly IKeyFailurePolicy _fallback;

    /// <summary>Creates a dispatching policy.</summary>
    /// <param name="byProvider">Policies keyed by provider name, matched case-insensitively.</param>
    /// <param name="fallback">Used for keys with no provider or no registered policy.</param>
    public CompositeFailurePolicy(
        IReadOnlyDictionary<string, IKeyFailurePolicy> byProvider,
        IKeyFailurePolicy? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(byProvider);

        _byProvider = new Dictionary<string, IKeyFailurePolicy>(byProvider, StringComparer.OrdinalIgnoreCase);
        _fallback = fallback ?? KeyFailurePolicies.Generic;
    }

    /// <inheritdoc />
    public KeyVerdict Classify(in KeyFailureContext context)
    {
        var policy = context.Key.Provider is { Length: > 0 } provider &&
                     _byProvider.TryGetValue(provider, out var match)
            ? match
            : _fallback;

        return policy.Classify(in context);
    }
}
