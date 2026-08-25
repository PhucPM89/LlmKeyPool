using System.Net.Http.Json;
using LlmKeyPool;
using LlmKeyPool.DependencyInjection;
using LlmKeyPool.Http;
using LlmKeyPool.Policies;
using LlmKeyPool.Samples;
using LlmKeyPool.Selection;
using LlmKeyPool.Storage;
using Microsoft.Extensions.DependencyInjection;

// A batch worker: push many chapters through a pool of keys, each with a small daily budget.
// One key is invalid on purpose, so the run shows every outcome the pool can produce.

const int Chapters = 50;
const int Concurrency = 4;

var keys = new[] { "AIzaSy-key-alpha-0001", "AIzaSy-key-bravo-0002", "AIzaSy-key-charlie-03", "AIzaSy-key-delta-0004", "AIzaSy-key-revoked-99" };
var provider = new SimulatedGeminiProvider(requestsPerDay: 8, invalidKeys: ["AIzaSy-key-revoked-99"]);

var services = new ServiceCollection();

services.AddLlmKeyPool("gemini", pool =>
{
    pool.Provider = "gemini";
    pool.AddKeys(keys);
    pool.FailurePolicy = KeyFailurePolicies.Gemini;

    // Spacing hits out across the pool suits per-minute limits better than plain rotation.
    pool.Selector = KeySelectors.LeastRecentlyUsed;
    pool.MaxConcurrencyPerKey = 2;

    // Cooldowns outlive the process, so restarting does not walk back into an empty budget.
    pool.PersistTo(new FileKeyStateStore("state/gemini-keys.json"));
});

services
    .AddHttpClient("gemini", client => client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/"))
    .AddLlmKeyPool("gemini", o =>
    {
        o.Placement = KeyPlacement.Header("x-goog-api-key");
        o.MaxKeyAttempts = 5;
    })
    .ConfigurePrimaryHttpMessageHandler(() => provider);   // real runs drop this line

await using var root = services.BuildServiceProvider();
var pool = root.GetRequiredService<IKeyPoolProvider>().Get("gemini");
var http = root.GetRequiredService<IHttpClientFactory>().CreateClient("gemini");

Console.WriteLine($"Dịch {Chapters} chương qua {keys.Length} key, mỗi key {8} request/ngày.");
Console.WriteLine($"Tổng hạn mức khả dụng: {(keys.Length - 1) * 8} request. Cố tình đặt thiếu để thấy pool cạn.\n");

var done = 0;
var failed = 0;
DateTimeOffset? resumeAt = null;

await Parallel.ForEachAsync(
    Enumerable.Range(1, Chapters),
    new ParallelOptions { MaxDegreeOfParallelism = Concurrency },
    async (chapter, ct) =>
    {
        try
        {
            using var response = await http.PostAsJsonAsync(
                "models/gemini-2.5-flash:generateContent",
                new { contents = new[] { new { parts = new[] { new { text = $"Chương {chapter}" } } } } },
                ct);

            if (response.IsSuccessStatusCode)
            {
                var completed = Interlocked.Increment(ref done);
                if (completed % 5 == 0)
                {
                    Console.WriteLine($"  ✓ {completed,3}/{Chapters} chương");
                }
            }
            else
            {
                Interlocked.Increment(ref failed);
            }
        }
        catch (NoKeyAvailableException error)
        {
            // Every key is cooling. For a batch job this is a scheduling signal, not a crash:
            // park until EarliestAvailableAt instead of hammering a spent pool.
            Interlocked.Increment(ref failed);
            resumeAt ??= error.EarliestAvailableAt;
        }
        catch (KeyPoolExhaustedException)
        {
            Interlocked.Increment(ref failed);
        }
    });

Console.WriteLine($"\nXong: {done} thành công, {failed} thất bại. Provider phục vụ {provider.Served} request.");

if (resumeAt is { } when)
{
    Console.WriteLine($"Pool cạn key. Sớm nhất có thể chạy lại: {when:u} (còn {when - DateTimeOffset.UtcNow:hh\\:mm\\:ss}).");
    Console.WriteLine("Job batch thật sẽ ngủ tới lúc đó rồi chạy tiếp, thay vì retry vô ích.");
}

Console.WriteLine("\nTrạng thái pool:\n");
Console.WriteLine($"{"key",-16} {"status",-10} {"quota",-18} {"còn lại",-12} {"ok/lỗi",-8} tokens");
Console.WriteLine(new string('-', 78));

var now = DateTimeOffset.UtcNow;
foreach (var state in pool.Inspect())
{
    var remaining = state.RemainingCooldown(now);
    Console.WriteLine(
        $"{state.KeyId,-16} {state.Status,-10} {(state.LastQuotaClass == QuotaClass.None ? "-" : state.LastQuotaClass.ToString()),-18} " +
        $"{(remaining > TimeSpan.Zero ? $"{remaining:hh\\:mm\\:ss}" : "-"),-12} " +
        $"{state.SuccessCount + "/" + state.FailureCount,-8} {state.TokensUsed}");
}

Console.WriteLine($"""

    Đọc gì từ bảng trên:
      • Key revoked trả 401 nên bị Disabled vĩnh viễn, không key nào khác bị phạt lây.
      • Key hết hạn mức ngày mang quota RequestsPerDay và nghỉ tới lần reset thật.
        Provider giả có gợi ý "Please retry in 5.0s" trong body — pool cố tình bỏ qua,
        vì 5 giây sau hạn mức ngày vẫn cạn.
      • Cột tokens bằng 0 vì handler HttpClient không đọc body response, nên không
        biết số token. Muốn đếm token thì dùng pool.ExecuteAsync và tự gọi
        lease.ReportSuccess(tokensUsed) sau khi parse.
      • Trạng thái đã flush vào state/gemini-keys.json bằng pool.SaveStateAsync().
        Chạy lại lần nữa sẽ thấy pool nhớ cooldown và cạn ngay từ đầu, 0 request.
    """);
