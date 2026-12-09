using System.Net;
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
/// For streaming responses (<see cref="HttpCompletionOption.ResponseHeadersRead"/>), the key's
/// concurrency slot stays reserved until the response stream reaches EOF or is disposed.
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
        var canBuffer = maxAttempts > 1 &&
            (request.Content is null ||
             request.Content.Headers.ContentLength is not { } contentLength ||
             contentLength <= _options.MaxBufferedRequestBodyBytes);

        if (!canBuffer)
        {
            maxAttempts = 1;
        }

        var rotating = maxAttempts > 1;

        // Rotation replays the request, and a content stream can only be read once.
        var body = rotating && request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            : null;

        request.Options.TryGetValue(KeyPoolHandlerOptions.RentOptionsKey, out var perRequestRent);

        var tried = new List<string>(maxAttempts);
        HttpResponseMessage? lastFailure = null;
        HttpRequestMessage? lastFailureRequest = null;
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            IKeyLease lease;
            try
            {
                var rentOptions = new RentOptions
                {
                    RequireTag = perRequestRent?.RequireTag ?? _options.RequireTag,
                    AffinityKey = perRequestRent?.AffinityKey,
                    Scope = perRequestRent?.Scope ?? _options.Scope,
                    MaxWait = perRequestRent?.MaxWait ?? _options.MaxWait,
                    Exclude = Combine(perRequestRent?.Exclude, tried),
                };

                lease = await _pool
                    .RentAsync(rentOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastFailure is not null || lastError is not null)
            {
                // Out of keys, but an earlier provider response explains why. Report that instead.
                break;
            }

            var leaseTransferred = false;
            try
            {
                tried.Add(lease.Key.Id);

                var outgoing = rotating ? Clone(request, body) : request;
                ApplyEndpoint(outgoing, lease.Key);
                _options.Placement.Apply(outgoing, lease.Key);

                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(outgoing, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (rotating)
                    {
                        outgoing.Dispose();
                    }

                    lastError = exception;

                    if (!lease.ReportFailure(exception).ShouldRotate)
                    {
                        lastFailure?.Dispose();
                        lastFailureRequest?.Dispose();
                        throw;
                    }

                    continue;
                }
                catch
                {
                    if (rotating)
                    {
                        outgoing.Dispose();
                    }

                    lastFailure?.Dispose();
                    lastFailureRequest?.Dispose();
                    throw;
                }

                if (response.IsSuccessStatusCode)
                {
                    var now = _pool is KeyPool concrete ? concrete.TimeProvider.GetUtcNow() : DateTimeOffset.UtcNow;
                    lease.ReportSuccess(response, tokensUsed: 0, now: now);
                    lastFailure?.Dispose();
                    lastFailureRequest?.Dispose();

                    // Hold the concurrency lease across streaming bodies until EOF or disposal.
                    if (response.Content is not null)
                    {
                        response.Content = new LeaseHoldingHttpContent(response.Content, lease);
                        leaseTransferred = true;
                    }

                    return response;
                }

                var verdict = lease.ReportFailure(
                    response,
                    await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false));

                lastFailure?.Dispose();
                lastFailureRequest?.Dispose();
                lastFailure = response;
                lastFailureRequest = rotating ? outgoing : null;
                lastError = null;

                if (!verdict.ShouldRotate)
                {
                    return response;
                }
            }
            finally
            {
                if (!leaseTransferred)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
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

    private static void ApplyEndpoint(HttpRequestMessage request, ApiKey key)
    {
        if (key.Endpoint is not { IsAbsoluteUri: true } endpoint || request.RequestUri is null)
        {
            return;
        }

        var reqPath = request.RequestUri.IsAbsoluteUri
            ? request.RequestUri.AbsolutePath
            : request.RequestUri.OriginalString.Split('?')[0];

        var reqQuery = request.RequestUri.IsAbsoluteUri
            ? request.RequestUri.Query.TrimStart('?')
            : request.RequestUri.OriginalString.Contains('?')
                ? request.RequestUri.OriginalString[(request.RequestUri.OriginalString.IndexOf('?') + 1)..]
                : string.Empty;

        var basePath = endpoint.AbsolutePath.TrimEnd('/');
        var normalizedReqPath = reqPath.StartsWith('/') ? reqPath : "/" + reqPath;

        var combinedPath = basePath.Length == 0 ||
            normalizedReqPath.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedReqPath, basePath, StringComparison.OrdinalIgnoreCase)
            ? normalizedReqPath
            : basePath + normalizedReqPath;

        var mergedQuery = MergeQueryStrings(endpoint.Query.TrimStart('?'), reqQuery);

        var builder = new UriBuilder(endpoint)
        {
            Path = combinedPath,
            Query = mergedQuery,
        };

        request.RequestUri = builder.Uri;
    }

    private static string MergeQueryStrings(string baseQuery, string requestQuery)
    {
        if (baseQuery.Length == 0)
        {
            return requestQuery;
        }

        if (requestQuery.Length == 0)
        {
            return baseQuery;
        }

        var requestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reqSegments = requestQuery.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in reqSegments)
        {
            var eq = seg.IndexOf('=');
            var name = eq < 0 ? seg : seg[..eq];
            requestKeys.Add(Uri.UnescapeDataString(name));
        }

        var kept = new List<string>();
        foreach (var seg in baseQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = seg.IndexOf('=');
            var name = eq < 0 ? seg : seg[..eq];
            if (!requestKeys.Contains(Uri.UnescapeDataString(name)))
            {
                kept.Add(seg);
            }
        }

        kept.AddRange(reqSegments);
        return string.Join('&', kept);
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

    private static IReadOnlyCollection<string>? Combine(IReadOnlyCollection<string>? configured, List<string> tried)
    {
        if (tried.Count == 0)
        {
            return configured;
        }

        if (configured is not { Count: > 0 })
        {
            return tried;
        }

        return [.. configured, .. tried];
    }

    /// <summary>
    /// Wraps a successful response's content so the key's concurrency slot remains reserved until
    /// the body finishes streaming (EOF) or the response is disposed.
    /// </summary>
    private sealed class LeaseHoldingHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private IKeyLease? _lease;

        internal LeaseHoldingHttpContent(HttpContent inner, IKeyLease lease)
        {
            _inner = inner;
            _lease = lease;

            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            try
            {
                await _inner.CopyToAsync(stream, context).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseLeaseAsync().ConfigureAwait(false);
            }
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            try
            {
                await _inner.CopyToAsync(stream, context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseLeaseAsync().ConfigureAwait(false);
            }
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            var innerStream = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new LeaseReleasingStream(innerStream, this);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is { } contentLength)
            {
                length = contentLength;
                return true;
            }

            length = -1;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                ReleaseLeaseSync();
            }

            base.Dispose(disposing);
        }

        internal ValueTask ReleaseLeaseAsync()
        {
            var lease = Interlocked.Exchange(ref _lease, null);
            return lease is null ? ValueTask.CompletedTask : lease.DisposeAsync();
        }

        internal void ReleaseLeaseSync()
        {
            var lease = Interlocked.Exchange(ref _lease, null);
            if (lease is null)
            {
                return;
            }

            var task = lease.DisposeAsync();
            if (!task.IsCompletedSuccessfully)
            {
                // Avoid sync-over-async deadlocks if a custom lease performs async I/O on dispose.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Disposal on a synchronous path is best-effort.
                    }
                });
            }
        }
    }

    private sealed class LeaseReleasingStream : Stream
    {
        private readonly Stream _inner;
        private readonly LeaseHoldingHttpContent _owner;

        internal LeaseReleasingStream(Stream inner, LeaseHoldingHttpContent owner)
        {
            _inner = inner;
            _owner = owner;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read == 0)
            {
                _owner.ReleaseLeaseSync();
            }

            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read == 0)
            {
                _owner.ReleaseLeaseSync();
            }

            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    await _owner.ReleaseLeaseAsync().ConfigureAwait(false);
                }

                return read;
            }
            catch
            {
                await _owner.ReleaseLeaseAsync().ConfigureAwait(false);
                throw;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    await _owner.ReleaseLeaseAsync().ConfigureAwait(false);
                }

                return read;
            }
            catch
            {
                await _owner.ReleaseLeaseAsync().ConfigureAwait(false);
                throw;
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _owner.ReleaseLeaseSync();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await _owner.ReleaseLeaseAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
