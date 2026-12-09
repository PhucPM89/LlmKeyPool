using System.Security.Cryptography;
using System.Text;

namespace LlmKeyPool;

/// <summary>
/// A single credential in an <see cref="IKeyPool"/>.
/// </summary>
/// <remarks>
/// <see cref="Value"/> is the secret and must never be logged. Every diagnostic surface in this
/// library uses <see cref="Id"/>, a fingerprint that carries no secret material beyond the key's
/// public provider prefix.
/// </remarks>
public sealed class ApiKey : IEquatable<ApiKey>
{
    private readonly int _weight = 1;
    private readonly int? _maxConcurrency;

    /// <summary>Creates a key from its secret value.</summary>
    /// <param name="value">The secret.</param>
    /// <param name="id">
    /// Optional log-safe identifier. Defaults to <see cref="Fingerprint"/> of <paramref name="value"/>,
    /// which is stable across processes so persisted state survives a restart.
    /// </param>
    public ApiKey(string value, string? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        Value = value.Trim();
        Id = string.IsNullOrWhiteSpace(id) ? Fingerprint(Value) : id.Trim();
    }

    /// <summary>The secret. Never logged, never written to a <see cref="KeyPoolSnapshot"/>.</summary>
    public string Value { get; }

    /// <summary>Stable, log-safe identifier.</summary>
    public string Id { get; }

    /// <summary>Provider discriminator, used by <see cref="Policies.CompositeFailurePolicy"/> to pick a policy.</summary>
    public string? Provider { get; init; }

    /// <summary>
    /// Shared quota boundary (for example a Google Cloud project or OpenAI organization). When one
    /// key in a group enters a quota cooldown, sibling keys sharing the same group cool down with it.
    /// </summary>
    public string? QuotaGroup { get; init; }

    /// <summary>
    /// Optional base endpoint URI associated with this credential, for pooling across distinct
    /// regional deployments (such as multi-region Azure OpenAI endpoints).
    /// </summary>
    public Uri? Endpoint { get; init; }

    /// <summary>
    /// Tier priority for spillover routing. Lower values are preferred first (for example,
    /// <c>0</c> for primary PTU/paid capacity and <c>1</c> for backup capacity). Defaults to <c>0</c>.
    /// </summary>
    public int Priority { get; init; }

    /// <summary>
    /// Optional client-side rate and token budget enforced locally on this key. Overrides
    /// <see cref="KeyPoolOptions.DefaultKeyBudget"/> when set.
    /// </summary>
    public KeyBudget? Budget { get; init; }

    /// <summary>Relative share of traffic for weighted selection. Must be positive.</summary>
    public int Weight
    {
        get => _weight;
        init => _weight = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Weight must be positive.");
    }

    /// <summary>Per-key concurrency cap. Overrides <see cref="KeyPoolOptions.MaxConcurrencyPerKey"/>.</summary>
    public int? MaxConcurrency
    {
        get => _maxConcurrency;
        init => _maxConcurrency = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxConcurrency must be positive.");
    }

    /// <summary>Free-form labels, matched by <see cref="RentOptions.RequireTag"/>.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Masked. Printing an <see cref="ApiKey"/> never reveals the secret.</summary>
    public override string ToString() => $"ApiKey({Id})";

    /// <summary>
    /// Builds the log-safe fingerprint used as the default <see cref="Id"/>: a short provider
    /// prefix plus the leading bytes of a SHA-256 digest of the whole key.
    /// </summary>
    /// <remarks>
    /// The prefix is capped at four characters — enough to recognise the provider
    /// (<c>sk-</c>, <c>gsk_</c>, <c>AIza</c>), far too short to be usable on its own. The separator
    /// stays ASCII so the id survives JSON, log pipelines and dashboards unescaped.
    /// </remarks>
    public static string Fingerprint(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        var trimmed = value.Trim();
        var prefix = trimmed.Length <= 8 ? string.Empty : trimmed[..4];

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(trimmed), hash);
        var digest = Convert.ToHexString(hash[..4]).ToLowerInvariant();

        return prefix.Length == 0 ? digest : $"{prefix}~{digest}";
    }

    /// <inheritdoc />
    public bool Equals(ApiKey? other) =>
        other is not null && string.Equals(Id, other.Id, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ApiKey);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
}
