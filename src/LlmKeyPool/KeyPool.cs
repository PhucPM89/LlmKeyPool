using LlmKeyPool.Diagnostics;
using LlmKeyPool.Selection;
using LlmKeyPool.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmKeyPool;

/// <summary>
/// The default <see cref="IKeyPool"/> implementation.
/// </summary>
public sealed class KeyPool : IKeyPool, IDisposable
{
    // Landing a hair past the reset avoids retrying on the boundary and being told to wait again.
    private static readonly TimeSpan CooldownOvershoot = TimeSpan.FromMilliseconds(250);

    private readonly KeyPoolOptions _options;
    private readonly KeyEntry[] _entries;
    private readonly Dictionary<string, KeyEntry> _byId;
    private readonly ILogger _logger;
    private readonly KeyPoolDiagnostics _diagnostics;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private long _cursor;
    private bool _stateLoaded;

    /// <summary>Creates a pool.</summary>
    /// <param name="name">Pool name, used in diagnostics and as the persistence key.</param>
    /// <param name="options">Pool configuration. Must contain at least one key.</param>
    /// <param name="logger">Optional logger. Only fingerprints are ever logged.</param>
    public KeyPool(string name, KeyPoolOptions options, ILogger<KeyPool>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Keys.Count == 0)
        {
            throw new ArgumentException($"Key pool '{name}' was configured with no keys.", nameof(options));
        }

        Name = name;
        _options = options;
        _logger = logger ?? NullLogger<KeyPool>.Instance;

        _entries = options.Keys
            .Select(key => new KeyEntry(key, key.MaxConcurrency ?? options.MaxConcurrencyPerKey))
            .ToArray();

        _byId = _entries.ToDictionary(entry => entry.Key.Id, StringComparer.Ordinal);
        _diagnostics = new KeyPoolDiagnostics(name, this, Inspect);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public DateTimeOffset? EarliestAvailableAt
    {
        get
        {
            var now = _options.TimeProvider.GetUtcNow();
            return _entries.Any(entry => entry.IsAvailable(now)) ? null : EarliestCooldown(_entries);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IKeyLease> RentAsync(
        RentOptions? options = null,
        CancellationToken cancellationToken = default)
        => await RentCoreAsync(options, attempt: 1, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// Returning a value completes the call. To rotate onto another key, throw — that is the
    /// signal the pool classifies. A verdict reported without throwing still updates the key's
    /// health, it just does not abandon the result the delegate produced.
    /// </remarks>
    public async Task<T> ExecuteAsync<T>(
        Func<IKeyLease, CancellationToken, Task<T>> action,
        ExecuteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        var maxAttempts = options?.MaxKeyAttempts ?? _options.MaxKeyAttempts;
        var rent = options?.Rent ?? new RentOptions();
        var tried = new List<string>(maxAttempts);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            KeyLease lease;
            try
            {
                var scoped = rent with { Exclude = Combine(rent.Exclude, tried) };
                lease = await RentCoreAsync(scoped, attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (NoKeyAvailableException) when (lastError is not null)
            {
                // The pool is out of usable keys, but a real provider error explains why.
                break;
            }

            await using (lease.ConfigureAwait(false))
            {
                tried.Add(lease.Key.Id);

                try
                {
                    var result = await action(lease, cancellationToken).ConfigureAwait(false);
                    lease.ReportSuccessIfUnreported();
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    var verdict = lease.Verdict ?? lease.ReportFailure(exception);

                    if (!verdict.ShouldRotate)
                    {
                        throw;
                    }

                    _logger.LogDebug(
                        "Key pool '{Pool}' rotating off {KeyId} after attempt {Attempt}: {Reason}",
                        Name,
                        lease.Key.Id,
                        attempt,
                        verdict.Reason);
                }
            }
        }

        throw new KeyPoolExhaustedException(
            Name,
            tried.Count,
            tried,
            $"Key pool '{Name}' exhausted after {tried.Count} key attempt(s).",
            lastError);
    }

    /// <inheritdoc />
    public IReadOnlyList<KeyState> Inspect()
    {
        var now = _options.TimeProvider.GetUtcNow();
        return Array.ConvertAll(_entries, entry => entry.ToState(now));
    }

    /// <inheritdoc />
    public KeyPoolSnapshot ExportState() => new()
    {
        SchemaVersion = KeyPoolSnapshot.CurrentSchemaVersion,
        PoolName = Name,
        UpdatedAt = _options.TimeProvider.GetUtcNow(),
        Cursor = Interlocked.Read(ref _cursor),
        Keys = Array.ConvertAll(_entries, entry => entry.Export()),
    };

    /// <inheritdoc />
    public void ImportState(KeyPoolSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.SchemaVersion > KeyPoolSnapshot.CurrentSchemaVersion)
        {
            _logger.LogWarning(
                "Key pool '{Pool}' ignoring snapshot with unsupported schema version {Version}.",
                Name,
                snapshot.SchemaVersion);
            return;
        }

        Interlocked.Exchange(ref _cursor, Math.Max(0, snapshot.Cursor));

        foreach (var saved in snapshot.Keys)
        {
            // Keys are matched by fingerprint, so rotating an unrelated key out of configuration
            // never resurrects its cooldown onto a different credential.
            if (_byId.TryGetValue(saved.KeyId, out var entry))
            {
                entry.Import(saved);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask SaveStateAsync(CancellationToken cancellationToken = default) =>
        _options.StateStore.SaveAsync(ExportState(), cancellationToken);

    /// <summary>Re-enables a key that was disabled or is cooling.</summary>
    public bool Reinstate(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

        if (!_byId.TryGetValue(keyId, out var entry))
        {
            return false;
        }

        entry.Enable();
        return true;
    }

    internal KeyVerdict Classify(
        KeyEntry entry,
        int? statusCode,
        IReadOnlyDictionary<string, string>? headers,
        string? message,
        Exception? exception)
    {
        var context = new KeyFailureContext(
            entry.Key,
            statusCode,
            headers is null ? null : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
            message,
            exception,
            entry.ConsecutiveFailures,
            _options.TimeProvider.GetUtcNow());

        return _options.FailurePolicy.Classify(in context);
    }

    internal void ApplySuccess(KeyEntry entry, long tokensUsed)
    {
        entry.RecordSuccess(tokensUsed);
        ScheduleAutoSave();
    }

    internal void ApplyFailure(KeyEntry entry, KeyVerdict verdict)
    {
        var now = _options.TimeProvider.GetUtcNow();
        entry.RecordFailure(verdict, now);
        _diagnostics.RecordVerdict(verdict);

        if (verdict.Outcome == KeyOutcome.Unauthorized)
        {
            _logger.LogWarning(
                "Key pool '{Pool}' disabled {KeyId}: {Reason}",
                Name,
                entry.Key.Id,
                verdict.Reason);
        }
        else if (verdict.Cooldown > TimeSpan.Zero)
        {
            _logger.LogWarning(
                "Key pool '{Pool}' cooled {KeyId} for {Cooldown} ({QuotaClass}): {Reason}",
                Name,
                entry.Key.Id,
                verdict.Cooldown,
                verdict.QuotaClass,
                verdict.Reason);
        }

        ScheduleAutoSave();
    }

    private async ValueTask<KeyLease> RentCoreAsync(
        RentOptions? options,
        int attempt,
        CancellationToken cancellationToken)
    {
        await EnsureStateLoadedAsync(cancellationToken).ConfigureAwait(false);

        var maxWait = options?.MaxWait ?? _options.DefaultMaxWait;
        var deadline = _options.TimeProvider.GetUtcNow() + maxWait;
        var startedAt = _options.TimeProvider.GetTimestamp();
        using var activity = _diagnostics.StartRent(attempt);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = _options.TimeProvider.GetUtcNow();
            var candidates = Filter(options, now);

            if (candidates.Count == 0)
            {
                throw NoKeyAvailable(now, "no key matches the requested filters");
            }

            var available = candidates.Where(entry => entry.IsAvailable(now)).ToArray();

            if (available.Length > 0)
            {
                // Increment returns the post-increment value, so the first rent of a fresh pool
                // would otherwise start at the second key rather than the first.
                var context = new RentContext(
                    Interlocked.Increment(ref _cursor) - 1,
                    now,
                    options?.AffinityKey);

                var ordered = _options.Selector.Order(available, in context);

                foreach (var entry in ordered)
                {
                    if (entry.Gate.Wait(0, CancellationToken.None))
                    {
                        return Lease(entry, attempt, now, startedAt);
                    }
                }

                // Every usable key is at its concurrency limit. Waiting for a slot is bounded by
                // in-flight requests rather than by a provider's clock, so it is always allowed.
                var preferred = ordered[0];
                await preferred.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                var afterWait = _options.TimeProvider.GetUtcNow();
                if (preferred.IsAvailable(afterWait))
                {
                    return Lease(preferred, attempt, afterWait, startedAt);
                }

                // It went into cooldown while we queued; hand the slot back and re-select.
                preferred.Gate.Release();
                continue;
            }

            var earliest = EarliestCooldown(candidates);
            if (earliest is null)
            {
                throw NoKeyAvailable(now, "every key is disabled");
            }

            if (earliest.Value > deadline)
            {
                throw NoKeyAvailable(
                    now,
                    $"every key is cooling; the soonest is available at {earliest.Value:O}");
            }

            var delay = earliest.Value - now + CooldownOvershoot;
            await Task.Delay(delay, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private KeyLease Lease(KeyEntry entry, int attempt, DateTimeOffset now, long startedAt)
    {
        entry.OnRented(now);
        _diagnostics.RecordRent(entry.Key.Id, _options.TimeProvider.GetElapsedTime(startedAt).TotalMilliseconds);
        return new KeyLease(this, entry, attempt);
    }

    private List<KeyEntry> Filter(RentOptions? options, DateTimeOffset now)
    {
        var excluded = options?.Exclude;
        var requiredTag = options?.RequireTag;

        var result = new List<KeyEntry>(_entries.Length);

        foreach (var entry in _entries)
        {
            if (entry.IsDisabled)
            {
                continue;
            }

            if (excluded is { Count: > 0 } && excluded.Contains(entry.Key.Id))
            {
                continue;
            }

            if (requiredTag is { Length: > 0 } && !MatchesTag(entry.Key, requiredTag))
            {
                continue;
            }

            result.Add(entry);
        }

        return result;
    }

    private static bool MatchesTag(ApiKey key, string requiredTag)
    {
        var separator = requiredTag.IndexOf('=');
        if (separator < 0)
        {
            return key.Tags.ContainsKey(requiredTag);
        }

        var name = requiredTag[..separator];
        var value = requiredTag[(separator + 1)..];

        return key.Tags.TryGetValue(name, out var actual) &&
               string.Equals(actual, value, StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? EarliestCooldown(IReadOnlyList<KeyEntry> entries)
    {
        DateTimeOffset? earliest = null;

        foreach (var entry in entries)
        {
            if (entry.IsDisabled || entry.CooldownUntil is not { } until)
            {
                continue;
            }

            if (earliest is null || until < earliest)
            {
                earliest = until;
            }
        }

        return earliest;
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

    private NoKeyAvailableException NoKeyAvailable(DateTimeOffset now, string detail)
    {
        var states = Inspect();
        var earliest = EarliestCooldown(_entries);
        _diagnostics.RecordRentFailure(detail);

        return new NoKeyAvailableException(
            Name,
            earliest,
            states,
            $"Key pool '{Name}' has no usable key at {now:O}: {detail}.");
    }

    private async ValueTask EnsureStateLoadedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stateLoaded))
        {
            return;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _stateLoaded))
            {
                return;
            }

            var snapshot = await _options.StateStore
                .LoadAsync(Name, cancellationToken)
                .ConfigureAwait(false);

            if (snapshot is not null)
            {
                ImportState(snapshot);
            }

            Volatile.Write(ref _stateLoaded, true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A store that cannot be read must not take the application down with it: the pool
            // still works, it just starts from a clean slate.
            _logger.LogWarning(
                exception,
                "Key pool '{Pool}' could not load persisted state; starting empty.",
                Name);
            Volatile.Write(ref _stateLoaded, true);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private void ScheduleAutoSave()
    {
        if (!_options.AutoSaveState)
        {
            return;
        }

        _ = SaveQuietlyAsync();
    }

    /// <summary>Releases the pool's metric instruments.</summary>
    public void Dispose()
    {
        _diagnostics.Dispose();
        _loadGate.Dispose();
    }

    private async Task SaveQuietlyAsync()
    {
        try
        {
            await SaveStateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Key pool '{Pool}' could not persist state.", Name);
        }
    }
}
