using LlmKeyPool.Coordination;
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
    private readonly ILogger _logger;
    private readonly KeyPoolDiagnostics _diagnostics;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly object _updateLock = new();
    private readonly string _nodeId = Guid.NewGuid().ToString("N");
    private readonly IDisposable? _coordinatorSubscription;

    private EntrySet _entrySet;
    private TaskCompletionSource _slotSignal = CreateSlotSignal();
    private long _cursor;
    private bool _stateLoaded;
    private int _autoSaveState;
    private int _disposed;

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
        _entrySet = BuildEntrySet(options.Keys, existing: null, options.MaxConcurrencyPerKey, now: null, out _);
        _diagnostics = new KeyPoolDiagnostics(name, this, Inspect);
        _coordinatorSubscription = options.Coordinator?.Subscribe(name, ApplyRemoteMutation);
    }

    /// <inheritdoc />
    public string Name { get; }

    internal TimeProvider TimeProvider => _options.TimeProvider;

    /// <inheritdoc />
    public DateTimeOffset? EarliestAvailableAt
    {
        get
        {
            var now = _options.TimeProvider.GetUtcNow();
            var entries = Volatile.Read(ref _entrySet).Entries;
            return entries.Any(entry => entry.IsAvailable(now, scope: null, _options.DefaultKeyBudget))
                ? null
                : EarliestCooldown(entries, scope: null, now, _options.DefaultKeyBudget);
        }
    }

    /// <inheritdoc />
    public ValueTask<IKeyLease> RentAsync(
        RentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        // Zero-allocation synchronous fast path when state is loaded, no filters are active,
        // all keys share one priority tier, and every key is immediately available.
        if (Volatile.Read(ref _stateLoaded) &&
            options?.Exclude is not { Count: > 0 } &&
            options?.RequireTag is not { Length: > 0 })
        {
            var entrySet = Volatile.Read(ref _entrySet);
            if (entrySet.HasUniformPriority)
            {
                var now = _options.TimeProvider.GetUtcNow();
                var scope = options?.Scope;
                if (AllAvailable(entrySet.Entries, now, scope, _options.DefaultKeyBudget))
                {
                    var startedAt = _options.TimeProvider.GetTimestamp();
                    var fast = TryAcquireFromTier(entrySet.Entries, options, attempt: 1, now, startedAt, scope);
                    if (fast is not null)
                    {
                        using var activity = _diagnostics.StartRent(attempt: 1);
                        activity?.SetTag("llmkeypool.key.id", fast.Key.Id);
                        return ValueTask.FromResult<IKeyLease>(fast);
                    }
                }
            }
        }

        return RentSlowAsync(options, cancellationToken);
    }

    private async ValueTask<IKeyLease> RentSlowAsync(RentOptions? options, CancellationToken cancellationToken) =>
        await RentCoreAsync(options, attempt: 1, cancellationToken).ConfigureAwait(false);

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
        var entries = Volatile.Read(ref _entrySet).Entries;
        return Array.ConvertAll(entries, entry => entry.ToState(now));
    }

    /// <inheritdoc />
    public KeyPoolSnapshot ExportState()
    {
        var now = _options.TimeProvider.GetUtcNow();
        var entries = Volatile.Read(ref _entrySet).Entries;
        return new KeyPoolSnapshot
        {
            SchemaVersion = KeyPoolSnapshot.CurrentSchemaVersion,
            PoolName = Name,
            UpdatedAt = now,
            Cursor = Interlocked.Read(ref _cursor),
            Keys = Array.ConvertAll(entries, entry => entry.Export(now)),
        };
    }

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
        var byId = Volatile.Read(ref _entrySet).ById;

        foreach (var saved in snapshot.Keys)
        {
            // Keys are matched by fingerprint, so rotating an unrelated key out of configuration
            // never resurrects its cooldown onto a different credential.
            if (byId.TryGetValue(saved.KeyId, out var entry))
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

        if (!Volatile.Read(ref _entrySet).ById.TryGetValue(keyId, out var entry))
        {
            return false;
        }

        var now = _options.TimeProvider.GetUtcNow();
        entry.Enable(now.UtcTicks);
        NotifySlotAvailable();
        PublishMutation(new KeyPoolMutation
        {
            PoolName = Name,
            KeyId = keyId,
            Kind = KeyMutationKind.Reinstate,
            TimestampTicks = now.UtcTicks,
            OriginNodeId = _nodeId,
        });
        ScheduleAutoSave();
        return true;
    }

    /// <summary>Withdraws a key from service until explicitly reinstated.</summary>
    public bool Disable(string keyId, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

        if (!Volatile.Read(ref _entrySet).ById.TryGetValue(keyId, out var entry))
        {
            return false;
        }

        var now = _options.TimeProvider.GetUtcNow();
        var detail = reason ?? "manually disabled";
        entry.Disable(detail, now.UtcTicks);
        NotifySlotAvailable();
        PublishMutation(new KeyPoolMutation
        {
            PoolName = Name,
            KeyId = keyId,
            Kind = KeyMutationKind.Disable,
            TimestampTicks = now.UtcTicks,
            QuotaClass = QuotaClass.Auth,
            Reason = detail,
            OriginNodeId = _nodeId,
        });
        ScheduleAutoSave();
        return true;
    }

    /// <summary>
    /// Atomically replaces the pool's active key set without restarting. Keys whose
    /// <see cref="ApiKey.Id"/> remains unchanged preserve their live health, cooldowns and in-flight
    /// counters.
    /// </summary>
    public void UpdateKeys(IEnumerable<ApiKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var materialized = keys.ToList();
        if (materialized.Count == 0)
        {
            throw new ArgumentException($"Key pool '{Name}' must contain at least one key.", nameof(keys));
        }

        lock (_updateLock)
        {
            var now = _options.TimeProvider.GetUtcNow();
            var previous = _entrySet;
            var next = BuildEntrySet(materialized, previous.ById, _options.MaxConcurrencyPerKey, now, out var retired);
            Volatile.Write(ref _entrySet, next);

            foreach (var oldEntry in retired)
            {
                oldEntry.Retire();
            }
        }

        NotifySlotAvailable();
        ScheduleAutoSave();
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

    internal void ApplySuccess(
        KeyEntry entry,
        long tokensUsed,
        RateLimitFeedback? rateLimit,
        long rentedTimestamp,
        long firstTokenTimestamp,
        string? scope)
    {
        var now = _options.TimeProvider.GetUtcNow();
        var latencyMs = firstTokenTimestamp != 0
            ? _options.TimeProvider.GetElapsedTime(rentedTimestamp, firstTokenTimestamp).TotalMilliseconds
            : _options.TimeProvider.GetElapsedTime(rentedTimestamp).TotalMilliseconds;

        entry.RecordSuccess(tokensUsed, rateLimit, now, latencyMs, scope);

        if (rateLimit?.ExhaustedUntil(now) is { } exhaustedUntil)
        {
            PublishMutation(new KeyPoolMutation
            {
                PoolName = Name,
                KeyId = entry.Key.Id,
                Kind = KeyMutationKind.Cooldown,
                TimestampTicks = now.UtcTicks,
                CooldownUntilTicks = exhaustedUntil.UtcTicks,
                Scope = scope,
                QuotaClass = QuotaClass.RequestsPerMinute,
                Reason = "proactive rate-limit exhaustion",
                OriginNodeId = _nodeId,
            });

            if (entry.Key.QuotaGroup is { Length: > 0 } group)
            {
                PropagateGroupCooldown(
                    entry,
                    group,
                    exhaustedUntil - now,
                    QuotaClass.RequestsPerMinute,
                    "proactive rate-limit exhaustion",
                    now,
                    scope);
            }
        }

        // A succeeding probe unlocks full concurrency for waiting callers.
        NotifySlotAvailable();
        ScheduleAutoSave();
    }

    internal void ApplyFailure(KeyEntry entry, KeyVerdict verdict, string? scope)
    {
        var now = _options.TimeProvider.GetUtcNow();
        entry.RecordFailure(verdict, now, scope, _options.ProbeCooldownThreshold);
        _diagnostics.RecordVerdict(verdict);

        if (verdict.Outcome == KeyOutcome.Unauthorized)
        {
            _logger.LogWarning(
                "Key pool '{Pool}' disabled {KeyId}: {Reason}",
                Name,
                entry.Key.Id,
                verdict.Reason);
            PublishMutation(new KeyPoolMutation
            {
                PoolName = Name,
                KeyId = entry.Key.Id,
                Kind = KeyMutationKind.Disable,
                TimestampTicks = now.UtcTicks,
                QuotaClass = verdict.QuotaClass,
                Reason = verdict.Reason,
                OriginNodeId = _nodeId,
            });
            NotifySlotAvailable();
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

            PublishMutation(new KeyPoolMutation
            {
                PoolName = Name,
                KeyId = entry.Key.Id,
                Kind = KeyMutationKind.Cooldown,
                TimestampTicks = now.UtcTicks,
                CooldownUntilTicks = (now + verdict.Cooldown).UtcTicks,
                Scope = scope,
                QuotaClass = verdict.QuotaClass,
                Reason = verdict.Reason,
                OriginNodeId = _nodeId,
            });

            if (entry.Key.QuotaGroup is { Length: > 0 } group)
            {
                PropagateGroupCooldown(
                    entry,
                    group,
                    verdict.Cooldown,
                    verdict.QuotaClass,
                    verdict.Reason,
                    now,
                    scope);
            }

            NotifySlotAvailable();
        }

        ScheduleAutoSave();
    }

    internal void NotifySlotAvailable() =>
        Interlocked.Exchange(ref _slotSignal, CreateSlotSignal()).TrySetResult();

    private void PropagateGroupCooldown(
        KeyEntry source,
        string quotaGroup,
        TimeSpan cooldown,
        QuotaClass quotaClass,
        string? reason,
        DateTimeOffset now,
        string? scope)
    {
        var entries = Volatile.Read(ref _entrySet).Entries;
        foreach (var sibling in entries)
        {
            if (ReferenceEquals(sibling, source))
            {
                continue;
            }

            if (string.Equals(sibling.Key.QuotaGroup, quotaGroup, StringComparison.OrdinalIgnoreCase))
            {
                sibling.ApplyGroupCooldown(cooldown, quotaClass, reason, now, scope, _options.ProbeCooldownThreshold);
            }
        }
    }

    private async ValueTask<KeyLease> RentCoreAsync(
        RentOptions? options,
        int attempt,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await EnsureStateLoadedAsync(cancellationToken).ConfigureAwait(false);

        var maxWait = options?.MaxWait ?? _options.DefaultMaxWait;
        var maxSlotWait = options?.MaxSlotWait ?? _options.DefaultMaxSlotWait;
        var scope = options?.Scope;
        var initialNow = _options.TimeProvider.GetUtcNow();
        var deadline = initialNow + maxWait;
        DateTimeOffset? slotDeadline = maxSlotWait is { } sw ? initialNow + sw : null;
        var startedAt = _options.TimeProvider.GetTimestamp();
        using var activity = _diagnostics.StartRent(attempt);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var now = _options.TimeProvider.GetUtcNow();
            var entries = Volatile.Read(ref _entrySet).Entries;
            var candidates = Filter(entries, options);

            if (candidates.Count == 0)
            {
                throw NoKeyAvailable(now, candidates, scope, "no_matching_keys", "no key matches the requested filters");
            }

            var available = new List<KeyEntry>(candidates.Count);
            var hasMultiplePriorities = false;
            var firstPriority = 0;

            for (var i = 0; i < candidates.Count; i++)
            {
                var entry = candidates[i];
                if (!entry.IsAvailable(now, scope, _options.DefaultKeyBudget))
                {
                    continue;
                }

                if (available.Count == 0)
                {
                    firstPriority = entry.Key.Priority;
                }
                else if (entry.Key.Priority != firstPriority)
                {
                    hasMultiplePriorities = true;
                }

                available.Add(entry);
            }

            if (available.Count > 0)
            {
                // Capture the signal before scanning gates so a release racing with the scan
                // cannot be missed.
                var waitTask = Volatile.Read(ref _slotSignal).Task;

                var lease = hasMultiplePriorities
                    ? TryAcquireAcrossTiers(available, options, attempt, now, startedAt, scope)
                    : TryAcquireFromTier(available, options, attempt, now, startedAt, scope);

                if (lease is not null)
                {
                    return lease;
                }

                // Every usable key is at its concurrency limit (or already running a half-open
                // probe). Wait for any key to release a slot or change state, bounded by
                // MaxSlotWait when configured.
                if (slotDeadline is { } sd)
                {
                    var remaining = sd - _options.TimeProvider.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw NoKeyAvailable(
                            now,
                            candidates,
                            scope,
                            "all_saturated",
                            "every available key is at its concurrency limit");
                    }

                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delayTask = Task.Delay(remaining, _options.TimeProvider, delayCts.Token);
                    var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
                    if (ReferenceEquals(completed, waitTask))
                    {
                        delayCts.Cancel();
                        await waitTask.ConfigureAwait(false);
                    }
                    else
                    {
                        await delayTask.ConfigureAwait(false);
                    }
                }
                else
                {
                    await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            var earliest = EarliestCooldown(candidates, scope, now, _options.DefaultKeyBudget);
            if (earliest is null)
            {
                throw NoKeyAvailable(now, candidates, scope, "all_disabled", "every key is disabled");
            }

            if (earliest.Value > deadline)
            {
                throw NoKeyAvailable(
                    now,
                    candidates,
                    scope,
                    "all_cooling",
                    $"every key is cooling; the soonest is available at {earliest.Value:O}");
            }

            var jitter = _options.CooldownJitter > TimeSpan.Zero
                ? TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * _options.CooldownJitter.TotalMilliseconds)
                : TimeSpan.Zero;

            var delay = earliest.Value - now + CooldownOvershoot + jitter;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private KeyLease? TryAcquireAcrossTiers(
        List<KeyEntry> available,
        RentOptions? options,
        int attempt,
        DateTimeOffset now,
        long startedAt,
        string? scope)
    {
        var tiers = available
            .Select(entry => entry.Key.Priority)
            .Distinct()
            .OrderBy(priority => priority);

        foreach (var tier in tiers)
        {
            var tierEntries = new List<KeyEntry>(available.Count);
            for (var i = 0; i < available.Count; i++)
            {
                if (available[i].Key.Priority == tier)
                {
                    tierEntries.Add(available[i]);
                }
            }

            var lease = TryAcquireFromTier(tierEntries, options, attempt, now, startedAt, scope);
            if (lease is not null)
            {
                return lease;
            }
        }

        return null;
    }

    private KeyLease? TryAcquireFromTier(
        IReadOnlyList<KeyEntry> available,
        RentOptions? options,
        int attempt,
        DateTimeOffset now,
        long startedAt,
        string? scope)
    {
        // Increment returns the post-increment value, so the first rent of a fresh pool
        // would otherwise start at the second key rather than the first.
        var context = new RentContext(
            Interlocked.Increment(ref _cursor) - 1,
            now,
            options?.AffinityKey);

        var ordered = _options.Selector.Order(available, in context);

        for (var i = 0; i < ordered.Count; i++)
        {
            var entry = ordered[i];
            if (entry.TryAcquireSlot(now, scope, _options.DefaultKeyBudget, out var isProbe))
            {
                return Lease(entry, attempt, now, startedAt, scope, isProbe);
            }
        }

        return null;
    }

    private KeyLease Lease(
        KeyEntry entry,
        int attempt,
        DateTimeOffset now,
        long startedAt,
        string? scope,
        bool isProbe)
    {
        entry.OnRented(now);
        var rentedTimestamp = _options.TimeProvider.GetTimestamp();
        _diagnostics.RecordRent(entry.Key.Id, _options.TimeProvider.GetElapsedTime(startedAt).TotalMilliseconds);
        return new KeyLease(this, entry, attempt, scope, rentedTimestamp, isProbe);
    }

    private static List<KeyEntry> Filter(KeyEntry[] entries, RentOptions? options)
    {
        var excluded = options?.Exclude;
        var requiredTag = options?.RequireTag;

        var result = new List<KeyEntry>(entries.Length);

        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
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

    private static DateTimeOffset? EarliestCooldown(
        IReadOnlyList<KeyEntry> entries,
        string? scope,
        DateTimeOffset now,
        KeyBudget? defaultBudget)
    {
        DateTimeOffset? earliest = null;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsDisabled || entry.GetCooldownUntil(scope, now, defaultBudget) is not { } until)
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

    private NoKeyAvailableException NoKeyAvailable(
        DateTimeOffset now,
        IReadOnlyList<KeyEntry> candidates,
        string? scope,
        string metricReason,
        string detail)
    {
        var states = Inspect();
        var earliest = EarliestCooldown(candidates, scope, now, _options.DefaultKeyBudget);
        _diagnostics.RecordRentFailure(metricReason);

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

            if (_options.Coordinator is { } coordinator)
            {
                try
                {
                    var clusterMutations = await coordinator
                        .FetchAllAsync(Name, cancellationToken)
                        .ConfigureAwait(false);

                    foreach (var mutation in clusterMutations)
                    {
                        ApplyRemoteMutation(mutation);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        exception,
                        "Key pool '{Pool}' could not reconcile initial cluster state; continuing locally.",
                        Name);
                }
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
        if (!_options.AutoSaveState || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Coalesce concurrent outcomes into a single serialized drain so newer snapshots are never
        // overwritten by an older export racing into the state store.
        while (true)
        {
            var current = Volatile.Read(ref _autoSaveState);
            if (current == 0)
            {
                if (Interlocked.CompareExchange(ref _autoSaveState, 1, 0) == 0)
                {
                    _ = DrainAutoSaveAsync();
                    return;
                }
            }
            else if (current == 1)
            {
                if (Interlocked.CompareExchange(ref _autoSaveState, 2, 1) == 1)
                {
                    return;
                }
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>Releases the pool's metric instruments and synchronization primitives.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _coordinatorSubscription?.Dispose();
        _diagnostics.Dispose();
        _loadGate.Dispose();
        foreach (var entry in Volatile.Read(ref _entrySet).Entries)
        {
            entry.Retire();
        }
    }

    private void ApplyRemoteMutation(KeyPoolMutation mutation)
    {
        if (mutation is null ||
            Volatile.Read(ref _disposed) != 0 ||
            !string.Equals(mutation.PoolName, Name, StringComparison.Ordinal) ||
            string.Equals(mutation.OriginNodeId, _nodeId, StringComparison.Ordinal))
        {
            return;
        }

        var now = _options.TimeProvider.GetUtcNow();
        if (Volatile.Read(ref _entrySet).ById.TryGetValue(mutation.KeyId, out var entry) &&
            entry.ApplyRemoteMutation(mutation, now, _options.ProbeCooldownThreshold))
        {
            if (mutation.Kind == KeyMutationKind.Cooldown &&
                entry.Key.QuotaGroup is { Length: > 0 } group)
            {
                var remaining = TimeSpan.FromTicks(mutation.CooldownUntilTicks - now.UtcTicks);
                if (remaining > TimeSpan.Zero)
                {
                    PropagateGroupCooldown(
                        entry,
                        group,
                        remaining,
                        mutation.QuotaClass,
                        mutation.Reason,
                        now,
                        mutation.Scope);
                }
            }

            NotifySlotAvailable();
        }
    }

    private void PublishMutation(KeyPoolMutation mutation)
    {
        var coordinator = _options.Coordinator;
        if (coordinator is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = PublishMutationQuietlyAsync(coordinator, mutation);
    }

    private async Task PublishMutationQuietlyAsync(IKeyPoolCoordinator coordinator, KeyPoolMutation mutation)
    {
        try
        {
            await coordinator.PublishAsync(mutation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Key pool '{Pool}' could not publish cluster mutation for {KeyId}; continuing locally.",
                Name,
                mutation.KeyId);
        }
    }

    private async Task DrainAutoSaveAsync()
    {
        while (true)
        {
            try
            {
                await SaveStateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Key pool '{Pool}' could not persist state.", Name);
            }

            if (Interlocked.CompareExchange(ref _autoSaveState, 0, 1) == 1)
            {
                return;
            }

            Interlocked.Exchange(ref _autoSaveState, 1);
        }
    }

    private static EntrySet BuildEntrySet(
        IEnumerable<ApiKey> keys,
        Dictionary<string, KeyEntry>? existing,
        int defaultMaxConcurrency,
        DateTimeOffset? now,
        out List<KeyEntry> retired)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<KeyEntry>();
        retired = [];

        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!seen.Add(key.Id))
            {
                continue;
            }

            var effectiveMaxConcurrency = key.MaxConcurrency ?? defaultMaxConcurrency;

            if (existing is not null && existing.TryGetValue(key.Id, out var reused))
            {
                if (reused.MaxConcurrency == effectiveMaxConcurrency)
                {
                    reused.UpdateKeyMetadata(key);
                    entries.Add(reused);
                }
                else
                {
                    var replacement = new KeyEntry(key, effectiveMaxConcurrency);
                    replacement.Import(reused.Export(now ?? DateTimeOffset.UtcNow));
                    entries.Add(replacement);
                    retired.Add(reused);
                }
            }
            else
            {
                entries.Add(new KeyEntry(key, effectiveMaxConcurrency));
            }
        }

        if (existing is not null)
        {
            foreach (var (id, oldEntry) in existing)
            {
                if (!seen.Contains(id))
                {
                    retired.Add(oldEntry);
                }
            }
        }

        var array = entries.ToArray();
        var byId = array.ToDictionary(entry => entry.Key.Id, StringComparer.Ordinal);
        var hasUniformPriority = true;
        if (array.Length > 1)
        {
            var firstPriority = array[0].Key.Priority;
            for (var i = 1; i < array.Length; i++)
            {
                if (array[i].Key.Priority != firstPriority)
                {
                    hasUniformPriority = false;
                    break;
                }
            }
        }

        return new EntrySet(array, byId, hasUniformPriority);
    }

    private static bool AllAvailable(KeyEntry[] entries, DateTimeOffset now, string? scope, KeyBudget? defaultBudget)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (!entries[i].IsAvailable(now, scope, defaultBudget))
            {
                return false;
            }
        }

        return entries.Length > 0;
    }

    private static TaskCompletionSource CreateSlotSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record EntrySet(KeyEntry[] Entries, Dictionary<string, KeyEntry> ById, bool HasUniformPriority);
}
