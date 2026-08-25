# Samples

Both run with no API key and no network. They talk to
[`SimulatedGeminiProvider`](Shared/SimulatedGeminiProvider.cs), a stub that enforces a small
per-key budget and replies with the error shapes Gemini actually returns, including the
`"requests per day"` error that also carries a misleadingly short `"Please retry in 5.0s"`.

To point either sample at the real API, delete its `ConfigurePrimaryHttpMessageHandler(...)`
line and supply real keys.

## Worker — batch processing

```bash
cd samples/LlmKeyPool.Sample.Worker
dotnet run
```

Pushes 50 chapters through 5 keys that can serve 8 requests a day each, so the pool runs
dry on purpose. One key is revoked and returns 401.

```
Xong: 32 thành công, 18 thất bại. Provider phục vụ 32 request.
Pool cạn key. Sớm nhất có thể chạy lại: 2026-08-25 07:00:05Z (còn 00:11:02).

key              status     quota              còn lại      ok/lỗi   tokens
------------------------------------------------------------------------------
AIza~3c244730    Cooling    RequestsPerDay     00:11:02     8/1      0
AIza~038dec45    Cooling    RequestsPerDay     00:11:02     8/1      0
AIza~2f5a4f8c    Cooling    RequestsPerDay     00:11:02     8/2      0
AIza~fbabe743    Cooling    RequestsPerDay     00:11:02     8/2      0
AIza~2d322c9f    Disabled   Auth               -            0/2      0
```

Points worth reading the code for:

- The revoked key is **disabled**, not cooled, and no other key is punished for it.
- Spent keys wait for the real daily reset (midnight Pacific), not the 5 seconds the error
  body suggests.
- `NoKeyAvailableException.EarliestAvailableAt` tells a batch job when to wake up instead of
  retrying into an empty pool.
- State is flushed with `await pool.SaveStateAsync()` before exit. Run it a second time and
  the pool starts already dry, because the cooldowns survived. Delete `state/` to reset.

## API — key health over HTTP

```bash
cd samples/LlmKeyPool.Sample.Api
dotnet run
```

```bash
curl -X POST localhost:5199/translate -H 'Content-Type: application/json' -d '{"text":"xin chao"}'
curl localhost:5199/keypool
```

Three valid keys at 5 requests a day, so the 16th call starts failing:

```
HTTP/1.1 503 Service Unavailable
Retry-After: 473

{"title":"No API key is currently available","status":503,
 "detail":"Every key is cooling down. The soonest one becomes usable at 2026-08-25 07:00:05Z."}
```

`GET /keypool` returns `KeyState`, which holds fingerprints and never key values, so it is
safe to expose on an internal endpoint:

```json
{
  "keyId": "AIza~2d322c9f",
  "status": "Disabled",
  "quota": "Auth",
  "resumesIn": null,
  "successCount": 0,
  "failureCount": 1,
  "lastErrorSummary": "401 unauthorized"
}
```

`POST /keypool/{keyId}/reinstate` brings a disabled key back after the credential itself has
been fixed. Disabling is permanent by design, so returning a key to service is an explicit
operator action.
