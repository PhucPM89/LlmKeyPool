using System.Net.Http.Headers;

namespace LlmKeyPool.Http;

/// <summary>
/// Puts the rented key onto an outgoing request. Providers disagree about where it goes:
/// OpenAI wants a bearer token, Gemini a custom header or a query parameter.
/// </summary>
public abstract class KeyPlacement
{
    /// <summary>Applies <paramref name="key"/> to <paramref name="request"/>.</summary>
    public abstract void Apply(HttpRequestMessage request, ApiKey key);

    /// <summary>Sends the key in a named header, for example <c>x-goog-api-key</c>.</summary>
    public static KeyPlacement Header(string name) => new HeaderPlacement(name);

    /// <summary>Sends the key as an <c>Authorization</c> token.</summary>
    public static KeyPlacement BearerToken(string scheme = "Bearer") => new BearerPlacement(scheme);

    /// <summary>
    /// Appends the key as a query parameter.
    /// </summary>
    /// <remarks>
    /// Query strings show up in access logs and proxy logs on the way to the provider. Prefer a
    /// header where the API supports one.
    /// </remarks>
    public static KeyPlacement QueryString(string name) => new QueryStringPlacement(name);

    /// <summary>Applies the key however <paramref name="apply"/> says.</summary>
    public static KeyPlacement Custom(Action<HttpRequestMessage, ApiKey> apply) => new DelegatePlacement(apply);

    private sealed class HeaderPlacement : KeyPlacement
    {
        private readonly string _name;

        internal HeaderPlacement(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            _name = name;
        }

        public override void Apply(HttpRequestMessage request, ApiKey key)
        {
            // Clearing first keeps a retried request from carrying two keys at once.
            request.Headers.Remove(_name);
            request.Headers.TryAddWithoutValidation(_name, key.Value);
        }
    }

    private sealed class BearerPlacement : KeyPlacement
    {
        private readonly string _scheme;

        internal BearerPlacement(string scheme)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
            _scheme = scheme;
        }

        public override void Apply(HttpRequestMessage request, ApiKey key) =>
            request.Headers.Authorization = new AuthenticationHeaderValue(_scheme, key.Value);
    }

    private sealed class QueryStringPlacement : KeyPlacement
    {
        private readonly string _name;

        internal QueryStringPlacement(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            _name = name;
        }

        public override void Apply(HttpRequestMessage request, ApiKey key)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true } uri)
            {
                throw new InvalidOperationException(
                    "Query string key placement needs an absolute request URI. Set BaseAddress on the HttpClient.");
            }

            var builder = new UriBuilder(uri);
            var existing = builder.Query.TrimStart('?');
            var escapedName = Uri.EscapeDataString(_name);
            var pair = $"{escapedName}={Uri.EscapeDataString(key.Value)}";

            // Strip any prior occurrence of the parameter so a retried or pre-tagged URI never
            // carries two keys at once.
            var kept = new List<string>();
            if (existing.Length > 0)
            {
                foreach (var segment in existing.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = segment.IndexOf('=');
                    var rawName = eq < 0 ? segment : segment[..eq];
                    var decodedName = Uri.UnescapeDataString(rawName);
                    if (!string.Equals(decodedName, _name, StringComparison.OrdinalIgnoreCase))
                    {
                        kept.Add(segment);
                    }
                }
            }

            kept.Add(pair);
            builder.Query = string.Join('&', kept);
            request.RequestUri = builder.Uri;
        }
    }

    private sealed class DelegatePlacement : KeyPlacement
    {
        private readonly Action<HttpRequestMessage, ApiKey> _apply;

        internal DelegatePlacement(Action<HttpRequestMessage, ApiKey> apply)
        {
            ArgumentNullException.ThrowIfNull(apply);
            _apply = apply;
        }

        public override void Apply(HttpRequestMessage request, ApiKey key) => _apply(request, key);
    }
}
