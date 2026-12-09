using System.Net;
using System.Net.Http.Json;
using System.Text;
using LlmKeyPool.Http;
using LlmKeyPool.Policies;

namespace LlmKeyPool.Tests;

public class KeyPoolHandlerTests
{
    [Fact]
    public async Task A_key_is_injected_into_the_outgoing_request()
    {
        var stub = new StubHandler(_ => Ok());
        using var client = BuildClient(out var pool, stub, o => o.Placement = KeyPlacement.Header("x-goog-api-key"));

        using var response = await client.GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("test-key-1", stub.KeysSeen("x-goog-api-key").Single());
        Assert.Equal(1, pool.Inspect().Sum(state => state.SuccessCount));
    }

    [Fact]
    public async Task A_rate_limited_response_rotates_until_one_key_works()
    {
        // Succeed on the third attempt whichever keys the selector picks, so the test asserts
        // rotation rather than a particular rotation order.
        var stub = new StubHandler(request => request.Attempt < 3
            ? RateLimited("Quota exceeded: requests per minute")
            : Ok());

        using var client = BuildClient(out var pool, stub, o => o.Placement = KeyPlacement.Header("x-api-key"));

        using var response = await client.GetAsync("/v1/chat");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, stub.Requests.Count);
        Assert.Equal(3, stub.KeysSeen("x-api-key").Distinct().Count());
        Assert.Equal(2, pool.Inspect().Count(state => state.Status == KeyStatus.Cooling));
    }

    [Fact]
    public async Task Each_attempt_carries_exactly_one_key()
    {
        // Reusing a single request object across attempts would leave the previous key's header
        // in place and send two credentials at once.
        var stub = new StubHandler(_ => RateLimited("Quota exceeded: requests per minute"));
        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.Header("x-api-key"));

        using var response = await client.GetAsync("/v1/chat");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.All(stub.Requests, request => Assert.Single(request.Headers.GetValues("x-api-key")));
    }

    [Fact]
    public async Task The_request_body_is_replayed_on_every_attempt()
    {
        var stub = new StubHandler(request => request.Attempt < 2
            ? RateLimited("Quota exceeded: requests per minute")
            : Ok());

        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.Header("x-api-key"));

        using var response = await client.PostAsJsonAsync("/v1/chat", new { prompt = "hello" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Bodies.Count);
        Assert.All(stub.Bodies, body => Assert.Contains("hello", body, StringComparison.Ordinal));

        // Content headers have to survive the replay too, or the provider rejects the retry.
        Assert.Equal("application/json; charset=utf-8", stub.Requests[1].Content!.Headers.ContentType!.ToString());
    }

    [Fact]
    public async Task The_last_failure_is_returned_rather_than_thrown()
    {
        var stub = new StubHandler(_ => RateLimited("Quota exceeded: requests per minute"));
        using var client = BuildClient(out _, stub, o =>
        {
            o.Placement = KeyPlacement.Header("x-api-key");
            o.MaxKeyAttempts = 2;
        });

        using var response = await client.GetAsync("/v1/chat");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task The_caller_can_still_read_a_body_the_handler_inspected()
    {
        var stub = new StubHandler(_ => RateLimited("Quota exceeded: requests per day (RPD)"));
        using var client = BuildClient(out var pool, stub, o =>
        {
            o.Placement = KeyPlacement.Header("x-api-key");
            o.MaxKeyAttempts = 1;
        });

        using var response = await client.GetAsync("/v1/chat");

        Assert.Contains("requests per day", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The dimension appears only in the body, so reading it is what makes this a day-class
        // cooldown instead of an unnamed one.
        var cooled = pool.Inspect().Single(state => state.Status == KeyStatus.Cooling);
        Assert.Equal(QuotaClass.RequestsPerDay, cooled.LastQuotaClass);
    }

    [Fact]
    public async Task Reading_the_error_body_can_be_turned_off()
    {
        var stub = new StubHandler(_ => RateLimited("Quota exceeded: requests per day (RPD)"));
        using var client = BuildClient(out var pool, stub, o =>
        {
            o.Placement = KeyPlacement.Header("x-api-key");
            o.MaxKeyAttempts = 1;
            o.MaxErrorBodyBytes = 0;
        });

        using var response = await client.GetAsync("/v1/chat");

        // Without the body there is no dimension to read, so it falls back to the conservative
        // unnamed-quota path.
        var cooled = pool.Inspect().Single(state => state.Status == KeyStatus.Cooling);
        Assert.Equal(QuotaClass.Unknown, cooled.LastQuotaClass);
    }

    [Fact]
    public async Task A_fatal_status_is_returned_without_burning_further_keys()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("malformed payload"),
        });

        using var client = BuildClient(out var pool, stub, o => o.Placement = KeyPlacement.Header("x-api-key"));

        using var response = await client.GetAsync("/v1/chat");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Single(stub.Requests);
        Assert.All(pool.Inspect(), state => Assert.Equal(KeyStatus.Available, state.Status));
    }

    [Fact]
    public async Task A_transport_failure_rotates_and_surfaces_the_original_exception()
    {
        var stub = new StubHandler(_ => throw new HttpRequestException("connection reset"));
        using var client = BuildClient(out var pool, stub, o =>
        {
            o.Placement = KeyPlacement.Header("x-api-key");
            o.MaxKeyAttempts = 2;
        });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/v1/chat"));

        Assert.Equal("connection reset", error.Message);
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(pool.Inspect(), state => Assert.NotEqual(KeyStatus.Cooling, state.Status));
    }

    [Fact]
    public async Task An_invalid_key_is_disabled_and_never_tried_again()
    {
        var stub = new StubHandler(request => request.KeyOf("x-api-key") == "test-key-1"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("invalid credential") }
            : Ok());

        using var client = BuildClient(out var pool, stub, o => o.Placement = KeyPlacement.Header("x-api-key"));

        using var first = await client.GetAsync("/v1/chat");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(KeyStatus.Disabled, pool.Inspect().Single(s => s.KeyId == ApiKey.Fingerprint("test-key-1")).Status);

        var before = stub.Requests.Count;
        using var second = await client.GetAsync("/v1/chat");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.DoesNotContain("test-key-1", stub.KeysSeen("x-api-key").Skip(before));
    }

    [Fact]
    public async Task Bearer_placement_sets_the_authorization_header()
    {
        var stub = new StubHandler(_ => Ok());
        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.BearerToken());

        using var response = await client.GetAsync("/v1/chat");

        var authorization = stub.Requests[0].Headers.Authorization;
        Assert.NotNull(authorization);
        Assert.Equal("Bearer", authorization.Scheme);
        Assert.Equal("test-key-1", authorization.Parameter);
    }

    [Fact]
    public async Task Query_string_placement_appends_to_an_existing_query()
    {
        var stub = new StubHandler(_ => Ok());
        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.QueryString("key"));

        using var response = await client.GetAsync("/v1/chat?alt=sse");

        var query = stub.Requests[0].RequestUri!.Query;
        Assert.Contains("alt=sse", query, StringComparison.Ordinal);
        Assert.Contains("key=test-key-1", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_string_placement_replaces_an_existing_parameter_of_the_same_name()
    {
        var stub = new StubHandler(_ => Ok());
        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.QueryString("key"));

        using var response = await client.GetAsync("/v1/chat?alt=sse&key=stale-key");

        var query = stub.Requests[0].RequestUri!.Query;
        Assert.Contains("alt=sse", query, StringComparison.Ordinal);
        Assert.Contains("key=test-key-1", query, StringComparison.Ordinal);
        Assert.DoesNotContain("stale-key", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Per_request_rent_options_can_filter_keys_by_tag()
    {
        var stub = new StubHandler(_ => Ok());
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("paid-key-00000000000000")
            {
                Tags = new Dictionary<string, string> { ["tier"] = "paid" },
            });
            options.AddKey(new ApiKey("free-key-00000000000000")
            {
                Tags = new Dictionary<string, string> { ["tier"] = "free" },
            });
        });

        using var handler = new KeyPoolHandler(pool, new KeyPoolHandlerOptions
        {
            Placement = KeyPlacement.Header("x-api-key"),
        }) { InnerHandler = stub };

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://provider.test") };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/chat");
        request.Options.Set(KeyPoolHandlerOptions.RentOptionsKey, new RentOptions { RequireTag = "tier=paid" });

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("paid-key-00000000000000", stub.KeysSeen("x-api-key").Single());
    }

    [Fact]
    public async Task Custom_placement_runs_the_supplied_delegate()
    {
        var stub = new StubHandler(_ => Ok());
        using var client = BuildClient(out _, stub, o => o.Placement = KeyPlacement.Custom(
            (request, key) => request.Headers.TryAddWithoutValidation("x-custom", $"v1.{key.Value}")));

        using var response = await client.GetAsync("/v1/chat");

        Assert.Equal("v1.test-key-1", stub.Requests[0].Headers.GetValues("x-custom").Single());
    }

    private static HttpClient BuildClient(
        out KeyPool pool,
        StubHandler stub,
        Action<KeyPoolHandlerOptions> configure)
    {
        var (created, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.FailurePolicy = KeyFailurePolicies.Generic;
            options.AddKey("test-key-1");
            options.AddKey("test-key-2");
            options.AddKey("test-key-3");
        });

        pool = created;

        var handlerOptions = new KeyPoolHandlerOptions();
        configure(handlerOptions);

        var handler = new KeyPoolHandler(created, handlerOptions) { InnerHandler = stub };
        return new HttpClient(handler) { BaseAddress = new Uri("https://provider.test") };
    }

    private static HttpResponseMessage Ok() =>
        new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage RateLimited(string message) =>
        new(HttpStatusCode.TooManyRequests) { Content = new StringContent(message) };

    private sealed record StubRequest(HttpRequestMessage Message, int Attempt)
    {
        internal string? KeyOf(string header) =>
            Message.Headers.TryGetValues(header, out var values) ? values.FirstOrDefault() : null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<StubRequest, HttpResponseMessage> _respond;
        private int _attempts;

        internal StubHandler(Func<StubRequest, HttpResponseMessage> respond) => _respond = respond;

        internal List<HttpRequestMessage> Requests { get; } = [];

        internal List<string> Bodies { get; } = [];

        internal IEnumerable<string?> KeysSeen(string header) => Requests
            .Select(request => request.Headers.TryGetValues(header, out var values) ? values.FirstOrDefault() : null);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);

            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            var response = _respond(new StubRequest(request, ++_attempts));
            response.RequestMessage = request;
            return response;
        }
    }
}
