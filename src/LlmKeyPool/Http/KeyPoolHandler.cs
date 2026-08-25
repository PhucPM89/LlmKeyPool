using System.Runtime.ExceptionServices;

namespace LlmKeyPool.Http;

/// <summary>
/// Rents a key for every outgoing request, injects it, and rotates onto another key when the
/// response says the credential is the problem.
/// </summary>
/// <remarks>
/// The handler returns the last failed response rather than throwing, which is what callers
/// expect from <see cref="HttpClient"/>. Wrap it with Polly or call
/// <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/> to turn that into an exception.
/// </remarks>
public sealed class KeyPoolHandler : DelegatingHandler
{
    private readonly IKeyPool _pool;
    private readonly KeyPoolHandlerOptions _options;

    /// <summary>Creates a handler over <paramref name="pool"/>.</summary>
    public KeyPoolHandler(IKeyPool pool, KeyPoolHandlerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pool);

        _pool = pool;
        _options = options ?? new KeyPoolHandlerOptions();
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var maxAttempts = _options.MaxKeyAttempts;
        var rotating = maxAttempts > 1;

        // Rotation replays the request, and a content stream can only be read once.
        var body = rotating && request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var tried = new List<string>(maxAttempts);
        HttpResponseMessage? lastFailure = null;
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            IKeyLease lease;
            try
            {
                lease = await _pool
                    .RentAsync(new RentOptions { Exclude = tried, MaxWait = _options.MaxWait }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastFailure is not null || lastError is not null)
            {
                // Out of keys, but an earlier provider response explains why. Report that instead.
                break;
            }

            await using (lease.ConfigureAwait(false))
            {
                tried.Add(lease.Key.Id);

                var outgoing = rotating ? Clone(request, body) : request;
                _options.Placement.Apply(outgoing, lease.Key);

                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(outgoing, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lastError = exception;

                    if (!lease.ReportFailure(exception).ShouldRotate)
                    {
                        throw;
                    }

                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    lease.ReportSuccess();
                    lastFailure?.Dispose();
                    return response;
                }

                var verdict = lease.ReportFailure(
                    response,
                    await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false));

                lastFailure?.Dispose();
                lastFailure = response;

                if (!verdict.ShouldRotate)
                {
                    return response;
                }
            }
        }

        if (lastFailure is not null)
        {
            return lastFailure;
        }

        if (lastError is not null)
        {
            ExceptionDispatchInfo.Capture(lastError).Throw();
        }

        throw new KeyPoolExhaustedException(
            _pool.Name,
            tried.Count,
            tried,
            $"Key pool '{_pool.Name}' produced no usable key for {request.Method} {request.RequestUri}.",
            null);
    }

    // Buffering the body means the response is still readable by the caller afterwards.
    private async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (_options.MaxErrorBodyBytes == 0)
        {
            return null;
        }

        try
        {
            await response.Content.LoadIntoBufferAsync(_options.MaxErrorBodyBytes).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An unreadable or oversized error body is not worth failing the request over; the
            // status code and headers still classify.
            return null;
        }
    }

    private static HttpRequestMessage Clone(HttpRequestMessage request, byte[]? body)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in request.Options)
        {
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        }

        if (body is not null && request.Content is not null)
        {
            clone.Content = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }
}
