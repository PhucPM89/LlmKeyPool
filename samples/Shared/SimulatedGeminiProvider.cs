using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace LlmKeyPool.Samples;

/// <summary>
/// Stands in for a real provider so the samples run with no API key and no network.
/// Enforces a per-key daily and per-minute budget and replies with the error shapes Gemini
/// actually returns.
/// </summary>
/// <remarks>
/// The daily error deliberately carries a short <c>"Please retry in 5.0s"</c> alongside
/// "requests per day". That combination is not made up — providers send it — and it is the
/// exact trap the pool exists to handle: obeying the 5 seconds walks straight back into an
/// empty budget, so the day-class path ignores the hint and waits for the real reset.
/// </remarks>
public sealed class SimulatedGeminiProvider : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Usage> _usage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidKeys;
    private readonly string _keyHeader;
    private readonly int _requestsPerDay;
    private readonly int _requestsPerMinute;

    public SimulatedGeminiProvider(
        string keyHeader = "x-goog-api-key",
        int requestsPerDay = 8,
        int requestsPerMinute = 30,
        IEnumerable<string>? invalidKeys = null)
    {
        _keyHeader = keyHeader;
        _requestsPerDay = requestsPerDay;
        _requestsPerMinute = requestsPerMinute;
        _invalidKeys = new HashSet<string>(invalidKeys ?? [], StringComparer.Ordinal);
    }

    /// <summary>Requests served successfully, across all keys.</summary>
    public int Served => _usage.Values.Sum(usage => usage.Day);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var key = request.Headers.TryGetValues(_keyHeader, out var values)
            ? values.FirstOrDefault() ?? string.Empty
            : request.Headers.Authorization?.Parameter ?? string.Empty;

        if (key.Length == 0 || _invalidKeys.Contains(key))
        {
            return Task.FromResult(Json(HttpStatusCode.Unauthorized, """
                {"error":{"code":401,"message":"API key not valid. Please pass a valid API key.","status":"UNAUTHENTICATED"}}
                """));
        }

        var usage = _usage.GetOrAdd(key, static _ => new Usage());

        lock (usage)
        {
            var now = DateTimeOffset.UtcNow;
            usage.Minute.RemoveAll(at => now - at > TimeSpan.FromMinutes(1));

            if (usage.Day >= _requestsPerDay)
            {
                return Task.FromResult(Json(HttpStatusCode.TooManyRequests, """
                    {"error":{"code":429,"message":"Resource has been exhausted (e.g. check quota). Quota exceeded for quota metric 'Generate Content API requests per day' and limit 'GenerateRequestsPerDayPerProject-FreeTier'. Please retry in 5.0s.","status":"RESOURCE_EXHAUSTED"}}
                    """));
            }

            if (usage.Minute.Count >= _requestsPerMinute)
            {
                return Task.FromResult(Json(HttpStatusCode.TooManyRequests, """
                    {"error":{"code":429,"message":"Resource has been exhausted (e.g. check quota). Quota exceeded for quota metric 'Generate Content API requests per minute'. Please retry in 18.4s.","status":"RESOURCE_EXHAUSTED"}}
                    """));
            }

            usage.Day++;
            usage.Minute.Add(now);
        }

        return Task.FromResult(Json(HttpStatusCode.OK, """
            {"candidates":[{"content":{"parts":[{"text":"<bản dịch giả lập>"}]}}],"usageMetadata":{"totalTokenCount":734}}
            """));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Usage
    {
        internal int Day;
        internal List<DateTimeOffset> Minute { get; } = [];
    }
}
