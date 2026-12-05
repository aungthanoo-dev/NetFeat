using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Fallback;
using Polly.RateLimiting;
using Polly.Timeout;

namespace ResilienceApi;

internal static class ProviderDemo
{
    private static readonly HttpRequestOptionsKey<AttemptState> StateKey = new("DemoAttemptState");
    private static readonly Uri Primary = new("https://primary.demo/");
    private static readonly Uri Replica = new("https://replica.demo/");

    internal static void AddProviderDemo(this IServiceCollection services)
    {
        services.AddSingleton<ProviderDelay>();
        AddClient("plain");
        AddClient("standard").AddStandardResilienceHandler(ConfigureStandard);
        AddClient("circuit").AddStandardResilienceHandler(options =>
        {
            ConfigureStandard(options);
            options.CircuitBreaker.MinimumThroughput = 3;
            options.CircuitBreaker.FailureRatio = 1;
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(10);
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });
        AddClient("concurrency-limit").AddStandardResilienceHandler(options =>
        {
            ConfigureStandard(options);
            options.RateLimiter.DefaultRateLimiterOptions.PermitLimit = 1;
            options.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(5);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(6);
        });
        AddClient("fallback").AddResilienceHandler("fallback", pipeline =>
            pipeline.AddFallback(new FallbackStrategyOptions<HttpResponseMessage>
            {
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .HandleResult(response => response.StatusCode == HttpStatusCode.ServiceUnavailable),
                FallbackAction = args =>
                {
                    args.Outcome.Result?.Dispose();
                    var fallback = new HttpResponseMessage(HttpStatusCode.OK);
                    fallback.Headers.Add("X-Demo-Stale", "true");
                    return Outcome.FromResultAsValueTask(fallback);
                }
            }));
        AddClient("hedging").AddStandardHedgingHandler(routing => routing.ConfigureOrderedGroups(options =>
        {
            options.Groups.Add(new UriEndpointGroup { Endpoints = { new() { Uri = Primary, Weight = 100 } } });
            options.Groups.Add(new UriEndpointGroup { Endpoints = { new() { Uri = Replica, Weight = 100 } } });
        })).Configure(options =>
        {
            options.Hedging.Delay = TimeSpan.FromMilliseconds(100);
            options.Hedging.MaxHedgedAttempts = 1;
        });

        IHttpClientBuilder AddClient(string name) => services.AddHttpClient(name, client =>
        {
            client.BaseAddress = Primary;
            client.Timeout = name == "concurrency-limit" ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(5);
        }).ConfigurePrimaryHttpMessageHandler(sp => new SimulatedProvider(sp.GetRequiredService<ProviderDelay>()));
    }

    private static void ConfigureStandard(HttpStandardResilienceOptions options)
    {
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(1);
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(3);
        options.Retry.MaxRetryAttempts = 2;
        options.Retry.Delay = TimeSpan.FromMilliseconds(100);
        options.Retry.BackoffType = DelayBackoffType.Constant;
        options.Retry.UseJitter = false;
        options.Retry.DisableForUnsafeHttpMethods();
    }

    internal static async Task<IResult> RunAsync(string mode, string scenario, IHttpClientFactory clients,
        CancellationToken cancellationToken)
    {
        var resilientClient = scenario switch
        {
            "healthy" or "retry" or "attempt-timeout" or "total-timeout" => "standard",
            "circuit-failure" or "circuit-recovery" => "circuit",
            "concurrency-limit" or "fallback" or "hedging" => scenario,
            _ => null
        };
        if (resilientClient is null || mode is not ("plain" or "resilient"))
        {
            return Results.NotFound();
        }

        using var client = clients.CreateClient(mode == "plain" ? mode : resilientClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, scenario);
        var state = new AttemptState(scenario);
        request.Options.Set(StateKey, state);
        var start = Stopwatch.GetTimestamp();

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.Headers.Contains("X-Demo-Stale"))
            {
                return Report(200, "fallback", 503, providerStatus: "available", stale: true);
            }

            var status = (int)response.StatusCode;
            var endpoint = response.Headers.TryGetValues("X-Demo-Endpoint", out var endpoints)
                ? endpoints.Single()
                : null;
            return Report(status, response.IsSuccessStatusCode ? "success" : "provider-failure", status,
                providerEndpoint: endpoint);
        }
        catch (BrokenCircuitException)
        {
            return Report(503, "circuit-open");
        }
        catch (RateLimiterRejectedException)
        {
            return Report(429, "concurrency-limited");
        }
        catch (TimeoutRejectedException)
        {
            return Report(504, "timeout");
        }

        IResult Report(int status, string outcome, int? downstreamStatus = null, string? providerStatus = null,
            bool? stale = null, string? providerEndpoint = null) =>
            Results.Json(new DemoResult(mode, scenario, outcome, Volatile.Read(ref state.Attempts),
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, downstreamStatus, providerStatus, stale,
                providerEndpoint), statusCode: status);
    }

    private sealed class AttemptState(string scenario)
    {
        internal readonly string Scenario = scenario;
        internal int Attempts;
    }

    private sealed class SimulatedProvider(ProviderDelay delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.Options.TryGetValue(StateKey, out var state))
            {
                throw new InvalidOperationException("Missing demo attempt state.");
            }

            var attempt = Interlocked.Increment(ref state.Attempts);
            var scenario = state.Scenario;
            var replica = request.RequestUri!.Host == Replica.Host;
            var duration = scenario switch
            {
                "attempt-timeout" when attempt == 1 => TimeSpan.FromSeconds(2),
                "concurrency-limit" => TimeSpan.FromSeconds(3),
                "hedging" when !replica => TimeSpan.FromSeconds(2),
                _ => TimeSpan.Zero
            };
            if (duration > TimeSpan.Zero)
            {
                await delay.WaitAsync(scenario, duration, ct);
            }

            var status = scenario is "total-timeout" or "circuit-failure" or "fallback" ||
                         scenario == "retry" && attempt <= 2
                ? HttpStatusCode.ServiceUnavailable
                : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status);
            if (scenario == "total-timeout")
            {
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(10));
            }

            if (scenario == "hedging")
            {
                response.Headers.Add("X-Demo-Endpoint", replica ? "replica" : "primary");
            }

            return response;
        }
    }
}

public class ProviderDelay
{
    public virtual Task WaitAsync(string scenario, TimeSpan duration, CancellationToken cancellationToken) =>
        Task.Delay(duration, cancellationToken);
}

public sealed record DemoResult(string Mode, string Scenario, string Outcome, int Attempts, double ElapsedMs,
    int? DownstreamStatus, string? ProviderStatus, bool? Stale, string? ProviderEndpoint);

