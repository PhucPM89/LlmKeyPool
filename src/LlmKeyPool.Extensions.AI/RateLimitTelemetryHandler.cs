using LlmKeyPool.Policies;

namespace LlmKeyPool.Extensions.AI;

/// <summary>
/// Passive <see cref="DelegatingHandler"/> that observes proactive rate-limit headers on
/// successful (<c>200 OK</c>) responses from vendor SDK HTTP clients and hands them to the active
/// <see cref="PooledChatClient"/> call via an <see cref="AsyncLocal{T}"/> ambient slot—without
/// renting a second lease or interfering with SDK authentication.
/// </summary>
public sealed class RateLimitTelemetryHandler : DelegatingHandler
{
    private static readonly AsyncLocal<FeedbackSlot?> CurrentSlot = new();

    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a passive rate-limit telemetry handler.</summary>
    public RateLimitTelemetryHandler(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal static Scope BeginCapture()
    {
        var previous = CurrentSlot.Value;
        var slot = new FeedbackSlot();
        CurrentSlot.Value = slot;
        return new Scope(previous, slot);
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode && CurrentSlot.Value is { } slot)
        {
            var headers = response.ToHeaderDictionary();
            if (ProviderSignals.TryParseRateLimitFeedback(headers, _timeProvider.GetUtcNow(), out var feedback))
            {
                slot.Feedback = feedback;
            }
        }

        return response;
    }

    internal sealed class FeedbackSlot
    {
        internal RateLimitFeedback? Feedback;
    }

    internal readonly struct Scope(FeedbackSlot? previous, FeedbackSlot current) : IDisposable
    {
        internal RateLimitFeedback? Feedback => current.Feedback;

        public void Dispose() => CurrentSlot.Value = previous;
    }
}
