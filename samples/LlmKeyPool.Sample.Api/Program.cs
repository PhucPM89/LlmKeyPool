using System.Net.Http.Json;
using LlmKeyPool;
using LlmKeyPool.DependencyInjection;
using LlmKeyPool.Http;
using LlmKeyPool.Policies;
using LlmKeyPool.Samples;
using LlmKeyPool.Selection;

// A web service in front of a pooled provider. The point of interest is /keypool: key health
// is safe to expose because KeyState carries fingerprints, never key values.

var builder = WebApplication.CreateBuilder(args);

var provider = new SimulatedGeminiProvider(requestsPerDay: 5, invalidKeys: ["AIzaSy-key-revoked-99"]);

builder.Services.AddLlmKeyPool("gemini", pool =>
{
    pool.Provider = "gemini";
    pool.AddKeys(builder.Configuration["Gemini:ApiKeys"]
                 ?? "AIzaSy-key-alpha-0001,AIzaSy-key-bravo-0002,AIzaSy-key-charlie-03,AIzaSy-key-revoked-99");
    pool.FailurePolicy = KeyFailurePolicies.Gemini;
    pool.Selector = KeySelectors.LeastLoaded;
    pool.MaxConcurrencyPerKey = 4;
});

builder.Services
    .AddHttpClient("gemini", client => client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/"))
    .AddLlmKeyPool("gemini", o =>
    {
        o.Placement = KeyPlacement.Header("x-goog-api-key");
        o.MaxKeyAttempts = 3;
    })
    .ConfigurePrimaryHttpMessageHandler(() => provider);   // real runs drop this line

var app = builder.Build();

app.MapGet("/", () => Results.Text("""
    LlmKeyPool sample API

      GET  /keypool                        trạng thái từng key
      POST /translate   {"text":"..."}     gọi provider qua pool
      POST /keypool/{keyId}/reinstate      bật lại key đã bị disable

    Provider là giả lập: mỗi key 5 request/ngày, key ...revoked-99 luôn trả 401.
    Gọi /translate vài lần rồi xem /keypool để thấy key chuyển sang cooling.
    """));

// Safe to expose: fingerprints only, no key material anywhere in KeyState.
app.MapGet("/keypool", (IKeyPoolProvider pools) =>
{
    var pool = pools.Get("gemini");
    var now = DateTimeOffset.UtcNow;

    return Results.Ok(new
    {
        pool = pool.Name,
        earliestAvailableAt = pool.EarliestAvailableAt,
        keys = pool.Inspect().Select(state => new
        {
            state.KeyId,
            status = state.Status.ToString(),
            quota = state.LastQuotaClass == QuotaClass.None ? null : state.LastQuotaClass.ToString(),
            resumesIn = state.RemainingCooldown(now) is { Ticks: > 0 } left ? left.ToString(@"hh\:mm\:ss") : null,
            state.SuccessCount,
            state.FailureCount,
            state.InFlight,
            state.LastErrorSummary,
        }),
    });
});

app.MapPost("/translate", async (TranslateRequest body, HttpContext context, IHttpClientFactory factory, CancellationToken ct) =>
{
    var http = factory.CreateClient("gemini");

    try
    {
        using var response = await http.PostAsJsonAsync(
            "models/gemini-2.5-flash:generateContent",
            new { contents = new[] { new { parts = new[] { new { text = body.Text } } } } },
            ct);

        var payload = await response.Content.ReadAsStringAsync(ct);

        // The handler already rotated across keys. A failure reaching here means every key it
        // tried rejected the request, so it is a real 503 rather than something to retry blindly.
        return response.IsSuccessStatusCode
            ? Results.Ok(new { translated = payload })
            : Results.Problem(
                title: "Provider rejected the request on every key tried",
                detail: payload,
                statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (NoKeyAvailableException error)
    {
        // Not a 500. Nothing is broken — the pool simply has no usable key at this instant, and
        // it knows exactly when that changes. Handle this explicitly or it surfaces as a crash.
        if (error.EarliestAvailableAt is { } when)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((when - DateTimeOffset.UtcNow).TotalSeconds));
            context.Response.Headers.RetryAfter = seconds.ToString();
        }

        return Results.Problem(
            title: "No API key is currently available",
            detail: error.EarliestAvailableAt is { } at
                ? $"Every key is cooling down. The soonest one becomes usable at {at:u}."
                : "Every key has been disabled. Check the credentials in configuration.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapPost("/keypool/{keyId}/reinstate", (string keyId, IKeyPoolProvider pools) =>
{
    // Disabling is permanent by design, so bringing a key back is an explicit operator action
    // taken after the credential itself has been fixed.
    var pool = (KeyPool)pools.Get("gemini");
    return pool.Reinstate(keyId) ? Results.NoContent() : Results.NotFound();
});

app.Run();

internal sealed record TranslateRequest(string Text);
