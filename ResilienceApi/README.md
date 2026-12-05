# ResilienceApi

A simulated payment-provider status API demonstrating outbound HTTP retry, timeouts,
circuit breaking, concurrency limiting, fallback, and hedging.
See the [project index](../README.md) for the other demos.

## Contents

- [Quick start](#quick-start)
- [Demo and endpoint reference](#demo-and-endpoint-reference)
- [Response format](#response-format)
- [Resilience demonstrations](#resilience-demonstrations)
- [Troubleshooting and repeatable runs](#troubleshooting-and-repeatable-runs)

## Quick start

### Prerequisites

| Requirement | Used for |
| --- | --- |
| .NET 11 SDK | Restoring, running, and testing the API |

### Start the API

Run these commands from the solution root.

```powershell
dotnet restore NetFeat.sln
dotnet run --project ResilienceApi --launch-profile http
```

The HTTP profile sets Development and listens at http://localhost:5093.
Open [ResilienceApi.http](ResilienceApi.http) and run the healthy requests to establish a baseline.

### Run the integration tests

```powershell
dotnet test ResilienceApi.IntegrationTests
dotnet test ResilienceApi.IntegrationTests --logger "console;verbosity=detailed"
```

In Rider, open **Unit Tests**, select a case in **ResilienceTests**, and use the **Output**
pane to inspect test results. Run `dotnet test NetFeat.sln` for all demo suites.

### Configuration

The demo uses fixed settings in [ProviderDemo.cs](ProviderDemo.cs). The standard
pipeline retries twice at 100 ms intervals and sets a 1-second attempt timeout
and a 3-second total timeout. The plain client allows up to 5 seconds.
The concurrency scenario has a 5-second attempt timeout and a 6-second total
timeout so the admitted request can finish. The provider and replica are simulated
within the API process.

## Demo and endpoint reference

| Endpoint | Purpose |
| --- | --- |
| `GET /resilience/plain/{scenario}` | Send a provider request using a plain HTTP client. |
| `GET /resilience/resilient/{scenario}` | Run the same scenario using its configured resilience pipeline. |
| `GET /openapi/v1.json` | Inspect the API contract in Development. |

Unknown modes and scenarios return HTTP 404.

## Response format

```json
{
  "mode": "resilient",
  "scenario": "retry",
  "outcome": "success",
  "attempts": 3,
  "elapsedMs": 220,
  "downstreamStatus": 200,
  "providerStatus": null,
  "stale": null,
  "providerEndpoint": null
}
```

`attempts` counts actual provider calls. `downstreamStatus` reports the provider status
when the demo returns one. It is null for timeout and pipeline rejection outcomes.
The fallback populates `providerStatus` and `stale`. The hedging scenario identifies
the responding endpoint in `providerEndpoint`.

## Resilience demonstrations

### Retry

Run `retry` in both modes. The provider returns HTTP 503 on the first two calls.
Plain mode returns the first 503. Resilient mode returns HTTP 200 after three attempts.

### Timeouts

Run `attempt-timeout`. The first provider call takes two seconds. Plain mode
waits and returns HTTP 200. Resilient mode cancels that call after one second and
succeeds on the second attempt.

Run `total-timeout`. The provider returns HTTP 503 with `Retry-After: 10`.
Plain mode returns 503. Resilient mode reaches its three-second budget during
the retry wait and returns HTTP 504 with one attempt.

### Circuit breaker

Start with a fresh API process. Run resilient `circuit-failure` once. Its three
failed attempts open the circuit and the endpoint returns HTTP 503. Within 15 seconds,
run resilient `circuit-recovery` to see HTTP 503 with `circuit-open` and zero attempts.
After the 15-second break, run `circuit-recovery` again. A successful probe closes
the circuit, and subsequent calls reach the provider.

### Concurrency limiting

The resilient client allows one outbound provider call at a time with no queue.
Run these requests concurrently from PowerShell while the API is running.

```powershell
$url = 'http://localhost:5093/resilience/resilient/concurrency-limit'
$first = Start-Job { param($uri) curl.exe -s -w "\nHTTP %{http_code}\n" $uri } -ArgumentList $url
try {
    Wait-Job $first -Timeout 1 | Out-Null
    curl.exe -s -w "\nHTTP %{http_code}\n" $url
    Receive-Job $first -Wait
} finally {
    Remove-Job $first
}
```

During overlap, the admitted request returns HTTP 200 and the other returns HTTP 429
with `concurrency-limited` and zero provider attempts. Repeat with `plain` in the URL
to see both calls reach the provider. This limits outbound calls from the API.
[RateLimitApi](../RateLimitApi/README.md) limits inbound requests to the API.

### Fallback

Run `fallback` in both modes. Plain mode returns the provider's HTTP 503.
Resilient mode returns HTTP 200 with a seeded last-known status, `stale: true`,
and `downstreamStatus: 503`.

### Hedging

Run `hedging` in both modes. Plain mode waits for the simulated primary.
Resilient mode sends a second read to the replica after 100 ms. The replica
returns first and the pipeline cancels the primary. Expect two attempts and
`providerEndpoint: "replica"`.

## Troubleshooting and repeatable runs

- Restart the API to clear circuit state before repeating the breaker sequence.
- Repeat the concurrency commands if both calls complete successfully. The calls
  must overlap within the three-second provider delay to trigger rejection.
- Use the status, outcome, and attempt count to compare runs. Elapsed times vary with scheduling.
