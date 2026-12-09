using System.Net;
using System.Text;
using LlmKeyPool.Http;
using LlmKeyPool.Policies;
using LlmKeyPool.Selection;
using Microsoft.Extensions.Time.Testing;

namespace LlmKeyPool.Tests;

public class KeyPoolAdvancedTests
{
    [Fact]
    public async Task Rendezvous_hashing_only_remaps_sessions_whose_primary_key_was_removed()
    {
        var (pool, _) = TestPool.Create(keyCount: 10, options => options.Selector = KeySelectors.Affinity);

        var initial = new Dictionary<string, string>();
        for (var i = 0; i < 100; i++)
        {
            var session = $"session-{i}";
            await using var lease = await pool.RentAsync(new RentOptions { AffinityKey = session });
            initial[session] = lease.Key.Id;
        }

        // Disable one key; every session mapped to the remaining 9 keys must stay pinned.
        var victim = pool.Inspect()[0].KeyId;
        Assert.True(((IKeyPool)pool).Disable(victim, "maintenance"));

        var remappedUnaffected = 0;
        var remappedVictim = 0;
        foreach (var (session, originalKey) in initial)
        {
            await using var lease = await pool.RentAsync(new RentOptions { AffinityKey = session });
            Assert.NotEqual(victim, lease.Key.Id);

            if (originalKey == victim)
            {
                remappedVictim++;
            }
            else if (lease.Key.Id != originalKey)
            {
                remappedUnaffected++;
            }
        }

        Assert.True(remappedVictim > 0);
        Assert.Equal(0, remappedUnaffected);
    }

    [Fact]
    public async Task Half_open_probe_limits_concurrency_to_one_after_a_long_cooldown_until_success()
    {
        var (pool, time) = TestPool.Create(keyCount: 1, options =>
        {
            options.MaxConcurrencyPerKey = 4;
            options.ProbeCooldownThreshold = TimeSpan.FromMinutes(1);
        });

        await using (var lease = await pool.RentAsync())
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromMinutes(10), QuotaClass.RequestsPerMinute, "rpm"));
        }

        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        // First caller enters as the single half-open probe.
        var probe = await pool.RentAsync();
        Assert.Equal(1, pool.Inspect()[0].InFlight);

        // Second caller must wait until the probe succeeds rather than flooding the key.
        var waiter = pool.RentAsync().AsTask();
        Assert.False(waiter.IsCompleted);

        probe.ReportSuccess();
        await probe.DisposeAsync();

        await using var second = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        await using var third = await pool.RentAsync();
        Assert.Equal(2, pool.Inspect()[0].InFlight);
    }

    [Fact]
    public async Task Scoped_cooldown_blocks_only_the_exhausted_model_on_the_same_key()
    {
        var (pool, _) = TestPool.Create(keyCount: 1);

        await using (var proLease = await pool.RentAsync(new RentOptions { Scope = "gemini-2.5-pro" }))
        {
            proLease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(6), QuotaClass.RequestsPerDay, "pro rpd"));
        }

        // Same model is blocked.
        await Assert.ThrowsAsync<NoKeyAvailableException>(
            async () => await pool.RentAsync(new RentOptions { Scope = "gemini-2.5-pro" }));

        // A different model on the exact same key stays usable.
        await using var flashLease = await pool.RentAsync(new RentOptions { Scope = "gemini-2.5-flash" });
        Assert.NotNull(flashLease.Key);
    }

    [Fact]
    public async Task QuotaGroup_propagates_cooldown_to_sibling_keys_in_the_same_project()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("project-a-key-1-000000000") { QuotaGroup = "gcp-proj-a" });
            options.AddKey(new ApiKey("project-a-key-2-000000000") { QuotaGroup = "gcp-proj-a" });
            options.AddKey(new ApiKey("project-b-key-1-000000000") { QuotaGroup = "gcp-proj-b" });
        });

        await using (var lease = await pool.RentAsync())
        {
            Assert.Equal("gcp-proj-a", lease.Key.QuotaGroup);
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(4), QuotaClass.RequestsPerDay, "project rpd"));
        }

        // Next rent jumps straight to project B without wasting an attempt on project A's second key.
        await using var next = await pool.RentAsync();
        Assert.Equal("gcp-proj-b", next.Key.QuotaGroup);
    }

    [Fact]
    public async Task Priority_tiers_spill_over_to_backup_keys_only_when_primary_is_saturated_or_cooling()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.MaxConcurrencyPerKey = 1;
            options.AddKey(new ApiKey("primary-ptu-key-000000000") { Priority = 0 });
            options.AddKey(new ApiKey("backup-payg-key-000000000") { Priority = 1 });
        });

        await using var first = await pool.RentAsync();
        Assert.Equal(0, first.Key.Priority);

        // Primary is at concurrency cap, so the second concurrent request spills over to backup.
        await using var second = await pool.RentAsync();
        Assert.Equal(1, second.Key.Priority);
    }

    [Fact]
    public async Task Proactive_rate_limit_feedback_steers_MostHeadroom_and_avoids_429_when_zero()
    {
        var (pool, time) = TestPool.Create(keyCount: 2, options => options.Selector = KeySelectors.MostHeadroom);
        var now = time.GetUtcNow();

        string keyOneId;
        await using (var first = await pool.RentAsync())
        {
            keyOneId = first.Key.Id;
            first.ReportSuccess(tokensUsed: 100, new RateLimitFeedback
            {
                RequestsLimit = 100,
                RequestsRemaining = 5,
                RequestsResetAt = now.AddSeconds(30),
            });
        }

        string keyTwoId;
        await using (var second = await pool.RentAsync())
        {
            keyTwoId = second.Key.Id;
            Assert.NotEqual(keyOneId, keyTwoId);
            second.ReportSuccess(tokensUsed: 100, new RateLimitFeedback
            {
                RequestsLimit = 100,
                RequestsRemaining = 90,
                RequestsResetAt = now.AddSeconds(30),
            });
        }

        // MostHeadroom prefers key 2 (90% remaining vs 5%).
        await using (var third = await pool.RentAsync())
        {
            Assert.Equal(keyTwoId, third.Key.Id);
            // Key 2 hits 0 remaining on 200 OK -> proactively cools without recording a failure.
            third.ReportSuccess(tokensUsed: 100, new RateLimitFeedback
            {
                RequestsLimit = 100,
                RequestsRemaining = 0,
                RequestsResetAt = now.AddSeconds(45),
            });
        }

        var keyTwoState = pool.Inspect().Single(state => state.KeyId == keyTwoId);
        Assert.Equal(KeyStatus.Cooling, keyTwoState.Status);
        Assert.Equal(0, keyTwoState.FailureCount);

        await using var fourth = await pool.RentAsync();
        Assert.Equal(keyOneId, fourth.Key.Id);
    }

    [Fact]
    public async Task Adaptive_selector_steers_away_from_a_slow_key()
    {
        var (pool, time) = TestPool.Create(keyCount: 2, options => options.Selector = KeySelectors.Adaptive);

        string slowKeyId;
        await using (var slow = await pool.RentAsync())
        {
            slowKeyId = slow.Key.Id;
            time.Advance(TimeSpan.FromMilliseconds(4000));
            slow.ReportSuccess();
        }

        // Seed the fast key by excluding the slow key once.
        string fastKeyId;
        await using (var fast = await pool.RentAsync(new RentOptions { Exclude = [slowKeyId] }))
        {
            fastKeyId = fast.Key.Id;
            time.Advance(TimeSpan.FromMilliseconds(20));
            fast.ReportSuccess();
        }

        var fastPicks = 0;
        for (var i = 0; i < 20; i++)
        {
            await using var lease = await pool.RentAsync();
            if (lease.Key.Id == fastKeyId)
            {
                fastPicks++;
            }

            lease.ReportSuccess();
        }

        // With 2 keys, P2C always compares both and picks the 20ms key over the 4000ms key.
        Assert.Equal(20, fastPicks);
    }

    [Fact]
    public async Task UpdateKeys_hot_reloads_keys_while_preserving_existing_cooldowns()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey("keep-key-value-00000000000000");
            options.AddKey("drop-key-value-00000000000000");
        });

        var keepId = ApiKey.Fingerprint("keep-key-value-00000000000000");
        await using (var lease = await pool.RentAsync())
        {
            Assert.Equal(keepId, lease.Key.Id);
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(3), QuotaClass.RequestsPerDay, "rpd"));
        }

        pool.UpdateKeys([
            new ApiKey("keep-key-value-00000000000000"),
            new ApiKey("fresh-key-value-0000000000000"),
        ]);

        var states = pool.Inspect();
        Assert.Equal(2, states.Count);
        Assert.Equal(KeyStatus.Cooling, states.Single(s => s.KeyId == keepId).Status);

        await using var next = await pool.RentAsync();
        Assert.Equal(ApiKey.Fingerprint("fresh-key-value-0000000000000"), next.Key.Id);
    }

    [Fact]
    public async Task Streaming_response_holds_concurrency_slot_until_stream_finishes_or_disposes()
    {
        var (pool, _) = TestPool.Create(keyCount: 1, options => options.MaxConcurrencyPerKey = 1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new StreamingStubHandler(gate.Task);
        using var handler = new KeyPoolHandler(pool, new KeyPoolHandlerOptions
        {
            Placement = KeyPlacement.Header("x-api-key"),
            MaxKeyAttempts = 1,
        }) { InnerHandler = inner };

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://provider.test") };

        using var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/v1/stream"),
            HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Headers arrived, but the SSE stream is still open -> slot must still be held!
        Assert.Equal(1, pool.Inspect()[0].InFlight);

        gate.SetResult();
        var payload = await response.Content.ReadAsStringAsync();
        Assert.Equal("data: hello\n\n", payload);

        // Once the stream hits EOF, the lease is released immediately.
        Assert.Equal(0, pool.Inspect()[0].InFlight);
    }

    [Fact]
    public async Task KeyPoolHandler_rewrites_request_endpoint_per_key_for_multi_region_failover()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("east-key-000000000000000")
            {
                Endpoint = new Uri("https://eastus.openai.azure.com/openai/deployments/gpt4o/"),
            });
            options.AddKey(new ApiKey("sweden-key-0000000000000")
            {
                Endpoint = new Uri("https://swedencentral.openai.azure.com/openai/deployments/gpt4o/"),
            });
        });

        var seenUris = new List<Uri>();
        var inner = new DelegateHandler(request =>
        {
            seenUris.Add(request.RequestUri!);
            return request.RequestUri!.Host.StartsWith("eastus", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("requests per minute exceeded"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}"),
                };
        });

        using var handler = new KeyPoolHandler(pool, new KeyPoolHandlerOptions
        {
            Placement = KeyPlacement.Header("api-key"),
            MaxKeyAttempts = 2,
        }) { InnerHandler = inner };

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://placeholder.local/") };
        using var response = await client.GetAsync("chat/completions?api-version=2024-10-21");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, seenUris.Count);
        Assert.Equal("https://eastus.openai.azure.com/openai/deployments/gpt4o/chat/completions?api-version=2024-10-21", seenUris[0].ToString());
        Assert.Equal("https://swedencentral.openai.azure.com/openai/deployments/gpt4o/chat/completions?api-version=2024-10-21", seenUris[1].ToString());
    }

    [Fact]
    public void Anthropic_529_overloaded_and_spend_limit_classify_appropriately()
    {
        var key = new ApiKey("sk-ant-test-000000000000000");
        var now = TestPool.Start;

        var overloadedCtx = new KeyFailureContext(key, 529, null, "overloaded_error", null, 0, now);
        var overloaded = KeyFailurePolicies.Anthropic.Classify(in overloadedCtx);
        Assert.Equal(KeyOutcome.RateLimited, overloaded.Outcome);
        Assert.True(overloaded.Cooldown > TimeSpan.Zero);

        var spendCtx = new KeyFailureContext(key, 429, null, "enforced_spend_limit_reached", null, 0, now);
        var spend = KeyFailurePolicies.Anthropic.Classify(in spendCtx);
        Assert.Equal(KeyOutcome.Unauthorized, spend.Outcome);
        Assert.Equal(QuotaClass.Billing, spend.QuotaClass);
    }

    [Fact]
    public async Task Concurrent_rents_under_LeastLoaded_never_throw_inconsistent_sort_exceptions()
    {
        var (pool, _) = TestPool.Create(keyCount: 16, options =>
        {
            options.Selector = KeySelectors.LeastLoaded;
            options.MaxConcurrencyPerKey = 8;
        });

        await Task.WhenAll(Enumerable.Range(0, 32).Select(async _ =>
        {
            for (var i = 0; i < 40; i++)
            {
                await using var lease = await pool.RentAsync();
                await Task.Yield();
                lease.ReportSuccess();
            }
        }));

        Assert.Equal(32 * 40, pool.Inspect().Sum(state => state.SuccessCount));
    }

    [Fact]
    public async Task Expired_rate_limit_feedback_does_not_permanently_starve_a_recovered_key()
    {
        var (pool, time) = TestPool.Create(keyCount: 2, options => options.Selector = KeySelectors.MostHeadroom);
        var now = time.GetUtcNow();

        string keyOneId;
        await using (var first = await pool.RentAsync())
        {
            keyOneId = first.Key.Id;
            first.ReportSuccess(10, new RateLimitFeedback
            {
                RequestsLimit = 100,
                RequestsRemaining = 1,
                RequestsResetAt = now.AddSeconds(10),
            });
        }

        string keyTwoId;
        await using (var second = await pool.RentAsync())
        {
            keyTwoId = second.Key.Id;
            second.ReportSuccess(10, new RateLimitFeedback
            {
                RequestsLimit = 100,
                RequestsRemaining = 50,
                RequestsResetAt = now.AddSeconds(60),
            });
        }

        // Advance past key 1's reset (10s) while key 2 is still at 50%. Key 1 should now win at 100%.
        time.Advance(TimeSpan.FromSeconds(15));

        await using var third = await pool.RentAsync();
        Assert.Equal(keyOneId, third.Key.Id);
    }

    [Fact]
    public void Anthropic_input_and_output_token_rate_limit_headers_are_parsed_separately()
    {
        var now = TestPool.Start;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic-ratelimit-input-tokens-limit"] = "40000",
            ["anthropic-ratelimit-input-tokens-remaining"] = "38000",
            ["anthropic-ratelimit-input-tokens-reset"] = "2026-06-15T05:01:00Z",
            ["anthropic-ratelimit-output-tokens-limit"] = "8000",
            ["anthropic-ratelimit-output-tokens-remaining"] = "0",
            ["anthropic-ratelimit-output-tokens-reset"] = "2026-06-15T05:00:30Z",
        };

        Assert.True(ProviderSignals.TryParseRateLimitFeedback(headers, now, out var feedback));
        Assert.Equal(8000, feedback.OutputTokensLimit);
        Assert.Equal(0, feedback.OutputTokensRemaining);
        Assert.Equal(0.0, feedback.HeadroomRatioAt(now));
        Assert.Equal(now.AddSeconds(30), feedback.ExhaustedUntil(now));
        // After output reset passes, headroom recovers to input ratio (38000/40000 = 0.95).
        Assert.Equal(0.95, feedback.HeadroomRatioAt(now.AddSeconds(31))!.Value, precision: 3);
    }

    [Fact]
    public async Task Scoped_cooldowns_appear_in_Inspect_and_survive_export_import()
    {
        var (firstPool, time) = TestPool.Create(keyCount: 1);

        await using (var lease = await firstPool.RentAsync(new RentOptions { Scope = "gemini-2.5-pro" }))
        {
            lease.ReportVerdict(KeyVerdict.Rotate(TimeSpan.FromHours(4), QuotaClass.RequestsPerDay, "rpd"));
        }

        var inspected = firstPool.Inspect()[0];
        Assert.True(inspected.ScopedCooldowns.ContainsKey("gemini-2.5-pro"));

        var snapshot = firstPool.ExportState();
        var (secondPool, _) = TestPool.Create(keyCount: 1);
        secondPool.ImportState(snapshot);

        await Assert.ThrowsAsync<NoKeyAvailableException>(
            async () => await secondPool.RentAsync(new RentOptions { Scope = "gemini-2.5-pro" }));
        await using var flash = await secondPool.RentAsync(new RentOptions { Scope = "gemini-2.5-flash" });
        Assert.NotNull(flash.Key);
    }

    [Fact]
    public async Task UpdateKeys_applies_updated_metadata_and_retires_removed_keys_safely()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("alpha-key-000000000000000") { Priority = 1 });
            options.AddKey(new ApiKey("beta-key-0000000000000000") { Priority = 0 });
        });

        // Hold an in-flight lease on beta while retiring beta and promoting alpha to Priority 0.
        var betaLease = await pool.RentAsync();
        Assert.Equal(ApiKey.Fingerprint("beta-key-0000000000000000"), betaLease.Key.Id);

        pool.UpdateKeys([
            new ApiKey("alpha-key-000000000000000")
            {
                Priority = 0,
                Tags = new Dictionary<string, string> { ["tier"] = "vip" },
            },
        ]);

        // Releasing the retired key's in-flight lease must not throw ObjectDisposedException.
        await betaLease.DisposeAsync();

        await using var alpha = await pool.RentAsync(new RentOptions { RequireTag = "tier=vip" });
        Assert.Equal(0, alpha.Key.Priority);
    }

    [Fact]
    public async Task BoundedAffinity_pins_single_calls_and_spills_hot_tenant_bursts_to_next_HRW_key()
    {
        var (pool, _) = TestPool.Create(keyCount: 4, options =>
        {
            options.Selector = KeySelectors.BoundedAffinity(loadFactor: 1.25);
            options.MaxConcurrencyPerKey = 4;
        });

        // First call goes to HRW #1.
        await using var first = await pool.RentAsync(new RentOptions { AffinityKey = "hot-tenant" });

        // Concurrent burst from the same tenant spills to HRW #2 instead of piling onto HRW #1.
        await using var second = await pool.RentAsync(new RentOptions { AffinityKey = "hot-tenant" });
        Assert.NotEqual(first.Key.Id, second.Key.Id);
    }

    [Fact]
    public async Task MaxSlotWait_zero_fails_fast_when_all_keys_are_at_concurrency_limit()
    {
        var (pool, _) = TestPool.Create(keyCount: 1, options =>
        {
            options.MaxConcurrencyPerKey = 1;
            options.DefaultMaxSlotWait = TimeSpan.Zero;
        });

        await using var held = await pool.RentAsync();

        var error = await Assert.ThrowsAsync<NoKeyAvailableException>(async () => await pool.RentAsync());
        Assert.Contains("concurrency limit", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecordFirstToken_measures_TTFT_instead_of_total_generation_duration()
    {
        var (pool, time) = TestPool.Create(keyCount: 2, options => options.Selector = KeySelectors.Adaptive);

        string fastTtftKeyId;
        await using (var lease = await pool.RentAsync())
        {
            fastTtftKeyId = lease.Key.Id;
            time.Advance(TimeSpan.FromMilliseconds(50));
            lease.RecordFirstToken();
            // Long generation after first token (10s) must NOT penalize TTFT!
            time.Advance(TimeSpan.FromSeconds(10));
            lease.ReportSuccess();
        }

        string slowTtftKeyId;
        await using (var lease = await pool.RentAsync(new RentOptions { Exclude = [fastTtftKeyId] }))
        {
            slowTtftKeyId = lease.Key.Id;
            time.Advance(TimeSpan.FromMilliseconds(3000));
            lease.RecordFirstToken();
            lease.ReportSuccess();
        }

        await using var picked = await pool.RentAsync();
        Assert.Equal(fastTtftKeyId, picked.Key.Id);
    }

    [Fact]
    public async Task ApplyEndpoint_merges_endpoint_and_request_query_strings()
    {
        var (pool, _) = TestPool.Create(keyCount: 0, options =>
        {
            options.AddKey(new ApiKey("azure-key-000000000000000")
            {
                Endpoint = new Uri("https://eastus.openai.azure.com/openai/deployments/gpt4o/?api-version=2024-10-21"),
            });
        });

        Uri? captured = null;
        var inner = new DelegateHandler(request =>
        {
            captured = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        using var handler = new KeyPoolHandler(pool, new KeyPoolHandlerOptions
        {
            Placement = KeyPlacement.Header("api-key"),
        }) { InnerHandler = inner };

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://placeholder.local/") };
        using var response = await client.GetAsync("chat/completions?stream=true");

        Assert.NotNull(captured);
        Assert.Contains("api-version=2024-10-21", captured!.Query, StringComparison.Ordinal);
        Assert.Contains("stream=true", captured.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyBudget_enforces_local_RPM_and_token_caps_and_resets_at_window_boundary()
    {
        var (pool, time) = TestPool.Create(keyCount: 1, options =>
        {
            options.DefaultKeyBudget = new KeyBudget
            {
                RequestsPerMinute = 2,
                TokensPerMinute = 500,
            };
        });

        await using (var first = await pool.RentAsync())
        {
            first.ReportSuccess(tokensUsed: 200);
        }

        await using (var second = await pool.RentAsync())
        {
            second.ReportSuccess(tokensUsed: 200);
        }

        // 2 requests/min reached -> third request blocked locally without hitting provider 429.
        var error = await Assert.ThrowsAsync<NoKeyAvailableException>(async () => await pool.RentAsync());
        Assert.NotNull(error.EarliestAvailableAt);

        // At the exact :00 boundary (05:01:00), sliding window still weights prev minute at 100%,
        // preventing a 2x boundary burst.
        time.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<NoKeyAvailableException>(async () => await pool.RentAsync());

        // Advancing slightly into the next minute drops the weighted sum below 2 and allows 1 call.
        time.Advance(TimeSpan.FromSeconds(1));
        await using var third = await pool.RentAsync();
        Assert.NotNull(third.Key);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class StreamingStubHandler(Task releaseStream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var stream = new GatedReadStream(Encoding.UTF8.GetBytes("data: hello\n\n"), releaseStream);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class GatedReadStream(byte[] data, Task gate) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            if (_offset >= data.Length)
            {
                return 0;
            }

            var toCopy = Math.Min(buffer.Length, data.Length - _offset);
            data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return toCopy;
        }
    }
}
