namespace LlmKeyPool;

/// <summary>
/// Everything known about one failed attempt, handed to an <see cref="IKeyFailurePolicy"/>.
/// </summary>
/// <param name="Key">The key the attempt used.</param>
/// <param name="StatusCode">HTTP status code, when the failure came from a response.</param>
/// <param name="Headers">Response headers, when available. Read via <see cref="TryGetHeader"/>.</param>
/// <param name="Message">Provider error text or exception message. Often the only source of the quota dimension.</param>
/// <param name="Exception">The exception, when the attempt threw rather than returning a response.</param>
/// <param name="ConsecutiveFailures">Failures on this key since its last success, before this one.</param>
/// <param name="Now">Current time, from the pool's <see cref="TimeProvider"/>.</param>
public readonly record struct KeyFailureContext(
    ApiKey Key,
    int? StatusCode,
    IReadOnlyDictionary<string, string>? Headers,
    string? Message,
    Exception? Exception,
    int ConsecutiveFailures,
    DateTimeOffset Now)
{
    /// <summary>Reads a response header, case-insensitively.</summary>
    public bool TryGetHeader(string name, out string value)
    {
        if (Headers is not null && Headers.TryGetValue(name, out var found) && !string.IsNullOrWhiteSpace(found))
        {
            value = found;
            return true;
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>
/// Turns a failed attempt into a <see cref="KeyVerdict"/>.
/// </summary>
/// <remarks>
/// This is the extension point that carries provider knowledge. A <c>429</c> is not a generic
/// transient fault: it names a dimension (requests or tokens, per minute or per day) and implies
/// a recovery window that ranges from seconds to the provider's next daily reset.
/// </remarks>
public interface IKeyFailurePolicy
{
    /// <summary>Classifies one failure.</summary>
    KeyVerdict Classify(in KeyFailureContext context);
}
