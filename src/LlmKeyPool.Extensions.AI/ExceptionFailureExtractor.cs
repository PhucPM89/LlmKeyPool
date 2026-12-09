using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Reflection;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// Extracts HTTP status codes, response bodies, and headers from provider SDK exceptions (such as
/// <see cref="HttpRequestException"/>, OpenAI's <c>ClientResultException</c>, and Azure's
/// <c>RequestFailedException</c>) without taking hard dependencies on individual vendor SDKs.
/// </summary>
internal static class ExceptionFailureExtractor
{
    internal static KeyVerdict ReportFailure(
        IKeyLease lease,
        Exception exception,
        Func<Exception, IKeyLease, KeyVerdict?>? customClassifier)
    {
        if (customClassifier is not null && customClassifier(exception, lease) is { } custom)
        {
            lease.ReportVerdict(custom);
            return custom;
        }

        if (TryExtractStatusCode(exception, out var statusCode))
        {
            var (headers, body) = TryExtractRawResponse(exception);
            var message = string.IsNullOrWhiteSpace(body)
                ? exception.Message
                : $"{exception.Message} {body}";

            return lease.ReportFailure(statusCode, headers, message);
        }

        return lease.ReportFailure(exception);
    }

    internal static bool TryExtractStatusCode(Exception exception, out int statusCode)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } httpStatus })
            {
                statusCode = (int)httpStatus;
                return true;
            }

            // Duck-type System.ClientModel.ClientResultException.Status and
            // Azure.RequestFailedException.Status without referencing those assemblies.
            var type = current.GetType();
            if (TryReadStatusProperty(type, current, "Status", out statusCode) ||
                TryReadStatusProperty(type, current, "StatusCode", out statusCode))
            {
                return true;
            }
        }

        statusCode = 0;
        return false;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Best-effort duck-typing for third-party SDK exception properties; falls back safely when trimmed.")]
    private static bool TryReadStatusProperty(Type type, object instance, string propertyName, out int statusCode)
    {
        statusCode = 0;
        try
        {
            var prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length != 0)
            {
                return false;
            }

            var value = prop.GetValue(instance);
            switch (value)
            {
                case int code and >= 100 and <= 599:
                    statusCode = code;
                    return true;
                case HttpStatusCode httpCode:
                    statusCode = (int)httpCode;
                    return true;
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Best-effort duck-typing for third-party SDK GetRawResponse(); falls back safely when trimmed.")]
    private static (IReadOnlyDictionary<string, string>? Headers, string? Body) TryExtractRawResponse(Exception exception)
    {
        // Supports SDK exceptions exposing GetRawResponse()?.Headers and Content (e.g. ClientResultException).
        for (var current = exception; current is not null; current = current.InnerException)
        {
            try
            {
                var getRawResponse = current.GetType().GetMethod(
                    "GetRawResponse",
                    BindingFlags.Public | BindingFlags.Instance,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);

                var rawResponse = getRawResponse?.Invoke(current, null);
                if (rawResponse is null)
                {
                    continue;
                }

                var rawType = rawResponse.GetType();
                IReadOnlyDictionary<string, string>? headers = null;
                string? body = null;

                var headersProp = rawType.GetProperty("Headers", BindingFlags.Public | BindingFlags.Instance);
                if (headersProp is { CanRead: true } &&
                    headersProp.GetIndexParameters().Length == 0 &&
                    headersProp.GetValue(rawResponse) is System.Collections.IEnumerable enumerable)
                {
                    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in enumerable)
                    {
                        if (item is null)
                        {
                            continue;
                        }

                        var itemType = item.GetType();
                        var key = TryReadStringProperty(itemType, item, "Key") ?? TryReadStringProperty(itemType, item, "Name");
                        var val = TryReadStringProperty(itemType, item, "Value");
                        if (!string.IsNullOrWhiteSpace(key) && val is not null)
                        {
                            result[key] = val;
                        }
                    }

                    if (result.Count > 0)
                    {
                        headers = result;
                    }
                }

                var contentProp = rawType.GetProperty("Content", BindingFlags.Public | BindingFlags.Instance);
                if (contentProp is { CanRead: true } && contentProp.GetIndexParameters().Length == 0)
                {
                    var content = contentProp.GetValue(rawResponse);
                    var text = content?.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        body = text.Length > 2048 ? text[..2048] : text;
                    }
                }

                if (headers is not null || body is not null)
                {
                    return (headers, body);
                }
            }
            catch
            {
                // Never mask the original provider exception if reflection fails.
            }
        }

        return (null, null);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Best-effort property read on header key/value structs.")]
    private static string? TryReadStringProperty(Type type, object instance, string propertyName)
    {
        var prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        return prop is { CanRead: true } && prop.GetIndexParameters().Length == 0
            ? prop.GetValue(instance)?.ToString()
            : null;
    }
}
