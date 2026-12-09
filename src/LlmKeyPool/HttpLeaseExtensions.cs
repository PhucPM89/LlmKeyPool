using System.Net.Http.Headers;
using LlmKeyPool.Policies;

namespace LlmKeyPool;

/// <summary>
/// Convenience bridges between <see cref="HttpResponseMessage"/> and a lease.
/// </summary>
public static class HttpLeaseExtensions
{
    /// <summary>
    /// Flattens response and content headers into the case-insensitive dictionary a
    /// <see cref="IKeyFailurePolicy"/> reads. Repeated headers are joined with <c>", "</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ToHeaderDictionary(this HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Copy(response.Headers, headers);
        if (response.Content is not null)
        {
            Copy(response.Content.Headers, headers);
        }

        return headers;
    }

    /// <summary>
    /// Records success and extracts any proactive rate-limit headers from <paramref name="response"/>.
    /// </summary>
    public static void ReportSuccess(
        this IKeyLease lease,
        HttpResponseMessage response,
        long tokensUsed = 0,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(response);

        var headers = response.ToHeaderDictionary();
        var feedback = ProviderSignals.TryParseRateLimitFeedback(headers, now ?? DateTimeOffset.UtcNow, out var parsed)
            ? parsed
            : null;

        lease.ReportSuccess(tokensUsed, feedback);
    }

    /// <summary>
    /// Classifies a failed response through the pool's policy and applies the verdict.
    /// </summary>
    /// <param name="lease">The lease the request used.</param>
    /// <param name="response">The failed response.</param>
    /// <param name="body">
    /// The response body, if it has been read. Worth passing: for several providers the quota
    /// dimension appears only in the error text, and without it every <c>429</c> classifies as
    /// an unnamed dimension.
    /// </param>
    public static KeyVerdict ReportFailure(this IKeyLease lease, HttpResponseMessage response, string? body = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(response);

        return lease.ReportFailure(
            (int)response.StatusCode,
            response.ToHeaderDictionary(),
            string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
    }

    private static void Copy(HttpHeaders source, Dictionary<string, string> target)
    {
        foreach (var (name, values) in source)
        {
            target[name] = string.Join(", ", values);
        }
    }
}
