using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using ResilienceApi;

public sealed class ResilienceTests
{
    [Theory]
    [InlineData("plain", "healthy", 200, 1, "success")]
    [InlineData("resilient", "healthy", 200, 1, "success")]
    [InlineData("plain", "retry", 503, 1, "provider-failure")]
    [InlineData("resilient", "retry", 200, 3, "success")]
    [InlineData("plain", "attempt-timeout", 200, 1, "success")]
    [InlineData("resilient", "attempt-timeout", 200, 2, "success")]
    [InlineData("plain", "total-timeout", 503, 1, "provider-failure")]
    [InlineData("resilient", "total-timeout", 504, 1, "timeout")]
    [InlineData("plain", "fallback", 503, 1, "provider-failure")]
    [InlineData("resilient", "fallback", 200, 1, "fallback")]
    [InlineData("plain", "hedging", 200, 1, "success")]
    public async Task Scenario(string mode, string scenario, int status, int attempts, string outcome)
    {
        using var host = new DemoHost();
        using var client = host.CreateDemoClient();
        var result = await Check(client, $"{mode}/{scenario}", status, attempts, outcome);
        if (outcome == "fallback")
        {
            Assert.True(result.Stale);
            Assert.Equal("available", result.ProviderStatus);
            Assert.Equal(503, result.DownstreamStatus);
        }

        if (scenario == "hedging")
        {
            Assert.Equal("primary", result.ProviderEndpoint);
        }
    }

    [Fact]
    public async Task CircuitOpensAndRecovers()
    {
        using var host = new DemoHost();
        using var client = host.CreateDemoClient();
        await Check(client, "resilient/circuit-failure", 503, 3, "provider-failure");
        await Check(client, "resilient/circuit-recovery", 503, 0, "circuit-open");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (true)
        {
            using var response = await client.GetAsync("resilience/resilient/circuit-recovery", deadline.Token);
            var result = await response.Content.ReadFromJsonAsync<DemoResult>(deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                Assert.Equal(1, result!.Attempts);
                break;
            }

            Assert.Equal("circuit-open", result!.Outcome);
            await Task.Delay(50, deadline.Token);
        }

        await Check(client, "resilient/circuit-recovery", 200, 1, "success");
    }

    [Fact]
    public async Task OutboundPermitRejectsOverlappingCall()
    {
        var delay = new ControlledDelay();
        using var host = new DemoHost(delay);
        using var client = host.CreateDemoClient();
        var first = Check(client, "resilient/concurrency-limit", 200, 1, "success");
        await delay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Check(client, "resilient/concurrency-limit", 429, 0, "concurrency-limited");
        }
        finally
        {
            delay.Release.TrySetResult();
        }

        await first;
        await Check(client, "resilient/concurrency-limit", 200, 1, "success");
        await Task.WhenAll(Check(client, "plain/concurrency-limit", 200, 1, "success"),
            Check(client, "plain/concurrency-limit", 200, 1, "success"));
    }

    [Fact]
    public async Task HedgeCancelsSlowPrimary()
    {
        var delay = new ControlledDelay();
        using var host = new DemoHost(delay);
        using var client = host.CreateDemoClient();
        var result = await Check(client, "resilient/hedging", 200, 2, "success");
        Assert.Equal("replica", result.ProviderEndpoint);
        Assert.True(delay.Entered.Task.IsCompleted);
        await delay.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CallerCancellationReachesProvider()
    {
        var delay = new ControlledDelay();
        using var host = new DemoHost(delay);
        using var client = host.CreateDemoClient();
        using var cts = new CancellationTokenSource();
        var call = client.GetAsync("resilience/plain/attempt-timeout", cts.Token);
        await delay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await delay.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConcurrentRetriesHaveIndependentCounts()
    {
        using var host = new DemoHost();
        using var client = host.CreateDemoClient();
        await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Check(client, "resilient/retry", 200, 3, "success")));
    }

    [Theory]
    [InlineData("unexpected/healthy")]
    [InlineData("plain/unexpected")]
    public async Task UnknownRouteValuesReturn404(string path)
    {
        using var host = new DemoHost();
        using var client = host.CreateDemoClient();
        using var response = await client.GetAsync($"resilience/{path}");
        Assert.Equal(404, (int)response.StatusCode);
    }

    private static async Task<DemoResult> Check(HttpClient client, string path, int status, int attempts, string outcome)
    {
        using var response = await client.GetAsync($"resilience/{path}");
        Assert.Equal(status, (int)response.StatusCode);
        var result = Assert.IsType<DemoResult>(await response.Content.ReadFromJsonAsync<DemoResult>());
        Assert.Equal(attempts, result.Attempts);
        Assert.Equal(outcome, result.Outcome);
        return result;
    }

    private sealed class DemoHost(ProviderDelay? delay = null) : WebApplicationFactory<Program>
    {
        internal HttpClient CreateDemoClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureServices(services =>
            {
                services.PostConfigureAll<HttpStandardResilienceOptions>(options =>
                    options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(2));
                if (delay is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(delay));
                }
            });
        }
    }

    private sealed class ControlledDelay : ProviderDelay
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task WaitAsync(string scenario, TimeSpan duration, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
    }
}
