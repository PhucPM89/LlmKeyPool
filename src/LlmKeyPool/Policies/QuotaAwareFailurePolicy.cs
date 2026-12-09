namespace LlmKeyPool.Policies;

/// <summary>
/// The default classification algorithm: read the provider's own signals first, fall back to the
/// quota dimension named in the error text, and only then to a profile default.
/// </summary>
/// <remarks>
/// <para>Resolution order for a <c>429</c>:</para>
/// <list type="number">
///   <item><description><c>Retry-After</c> — the provider's own number.</description></item>
///   <item><description>Provider reset headers, duration then absolute timestamp.</description></item>
///   <item><description>A wait hint embedded in the error text.</description></item>
///   <item><description>The profile default for the dimension named in the text.</description></item>
/// </list>
/// <para>
/// The hint and the default are combined differently per dimension. For a per-minute limit the
/// provider's number is precise and wins outright. For a per-day limit it is routinely far too
/// short — a spent daily budget does not refill in the 30 seconds a <c>Retry-After</c> may claim —
/// so the longer of the two is used.
/// </para>
/// </remarks>
public sealed class QuotaAwareFailurePolicy : IKeyFailurePolicy
{
    /// <summary>Creates a policy from a provider profile.</summary>
    public QuotaAwareFailurePolicy(QuotaPolicyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Profile = profile;
    }

    /// <summary>The provider profile in use.</summary>
    public QuotaPolicyProfile Profile { get; }

    /// <inheritdoc />
    public KeyVerdict Classify(in KeyFailureContext context)
    {
        if (context.StatusCode is not { } status)
        {
            return ProviderSignals.IsContentRefusal(context.Message)
                ? KeyVerdict.ContentRefused("provider refused the content")
                : ClassifyException(context.Exception);
        }

        return status switch
        {
            429 => ClassifyRateLimit(context),
            401 => KeyVerdict.Disable("401 unauthorized"),
            402 => KeyVerdict.Disable("402 payment required", QuotaClass.Billing),
            403 => ClassifyForbidden(context),
            408 or 409 or 425 => KeyVerdict.Retryable($"{status} transient"),
            529 => ClassifyOverloaded(context),
            >= 500 => KeyVerdict.Retryable($"{status} upstream error"),
            >= 400 => ProviderSignals.IsContentRefusal(context.Message)
                ? KeyVerdict.ContentRefused("provider refused the content")
                : KeyVerdict.Fatal($"{status} client error"),
            _ => KeyVerdict.Retryable($"{status} unexpected"),
        };
    }

    private static KeyVerdict ClassifyException(Exception? exception) => exception switch
    {
        null => KeyVerdict.Retryable("unspecified failure"),
        TimeoutException => KeyVerdict.Retryable("timeout"),
        HttpRequestException => KeyVerdict.Retryable("transport failure"),
        TaskCanceledException => KeyVerdict.Retryable("attempt timed out"),
        _ => KeyVerdict.Retryable(exception.GetType().Name),
    };

    // Providers disagree on 403: some mean "bad credential", some mean "quota gone". The error
    // text is the only reliable discriminator, so a quota-shaped 403 goes down the quota path
    // rather than permanently disabling a key that is merely spent.
    private KeyVerdict ClassifyForbidden(in KeyFailureContext context)
    {
        var quota = ProviderSignals.ClassifyQuota(context.Message);
        return quota is QuotaClass.Unknown
            ? KeyVerdict.Disable("403 forbidden")
            : ClassifyRateLimit(context);
    }

    private KeyVerdict ClassifyOverloaded(in KeyFailureContext context)
    {
        var hint = ReadProviderHint(context);
        var cooldown = (hint ?? Profile.ConcurrencyCooldown) + Profile.Safety;
        if (cooldown > Profile.MaxCooldown)
        {
            cooldown = Profile.MaxCooldown;
        }

        return KeyVerdict.Rotate(cooldown, QuotaClass.Concurrency, $"{Profile.Name}: 529 overloaded");
    }

    private KeyVerdict ClassifyRateLimit(in KeyFailureContext context)
    {
        var quota = ProviderSignals.ClassifyQuota(context.Message);

        if (quota is QuotaClass.Billing && Profile.DisableOnBilling)
        {
            return KeyVerdict.Disable("balance exhausted", QuotaClass.Billing);
        }

        var hint = ReadProviderHint(context);
        var cooldown = CombineWithDefault(quota, hint, context);

        cooldown += Profile.Safety;
        if (cooldown > Profile.MaxCooldown)
        {
            cooldown = Profile.MaxCooldown;
        }

        var source = hint is null ? "profile default" : "provider hint";
        return KeyVerdict.Rotate(cooldown, quota, $"{Profile.Name}: {quota} via {source}");
    }

    private TimeSpan? ReadProviderHint(in KeyFailureContext context)
    {
        if (context.TryGetHeader("Retry-After", out var retryAfter) &&
            ProviderSignals.TryParseRetryAfter(retryAfter, context.Now, out var afterDelay))
        {
            return afterDelay;
        }

        foreach (var header in Profile.ResetDurationHeaders)
        {
            if (context.TryGetHeader(header, out var value) &&
                ProviderSignals.TryParseDuration(value, out var duration))
            {
                return duration;
            }
        }

        foreach (var header in Profile.ResetTimestampHeaders)
        {
            if (context.TryGetHeader(header, out var value) &&
                ProviderSignals.TryParseResetTimestamp(value, context.Now, out var untilReset))
            {
                return untilReset;
            }
        }

        return ProviderSignals.TryParseRetryHint(context.Message, out var hinted) ? hinted : null;
    }

    private TimeSpan CombineWithDefault(QuotaClass quota, TimeSpan? hint, in KeyFailureContext context)
    {
        switch (quota)
        {
            case QuotaClass.RequestsPerDay or QuotaClass.TokensPerDay:
                var fullReset = Profile.DailyResetTimeZone is { } zone
                    ? ProviderSignals.NextDailyReset(context.Now, zone) - context.Now
                    : Profile.DailyCooldown;
                return Max(hint, fullReset);

            case QuotaClass.RequestsPerMinute or QuotaClass.TokensPerMinute:
                return hint ?? Profile.MinuteCooldown;

            case QuotaClass.Concurrency:
                return hint ?? Profile.ConcurrencyCooldown;

            default:
                return Max(hint, Escalate(Profile.UnknownCooldown, context.ConsecutiveFailures));
        }
    }

    // A vague 429 tells us nothing about the window, so the first wait is a guess. Doubling on a
    // streak converges on the right order of magnitude without pinning a healthy key for a day
    // after one ambiguous response.
    private TimeSpan Escalate(TimeSpan baseline, int consecutiveFailures)
    {
        var steps = Math.Clamp(consecutiveFailures, 0, 8);
        var scaled = baseline * Math.Pow(2, steps);
        return scaled > Profile.MaxCooldown ? Profile.MaxCooldown : scaled;
    }

    private static TimeSpan Max(TimeSpan? hint, TimeSpan fallback) =>
        hint is { } value && value > fallback ? value : fallback;
}
