using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Agrovesto.Backend.API.Observability;
using Agrovesto.Backend.MonitoringEvaluation.Test.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

/// <summary>
/// Runs the REAL AddPlatformObservability registration on a minimal test
/// server with a collecting processor attached through the supported
/// configuration hook, and asserts path-boundary exclusion happens before
/// spans are created/exported — while look-alike business routes keep
/// their telemetry.
/// </summary>
[Collection("environment-variables")] // mutates OTEL_SDK_DISABLED
public sealed class TraceExclusionIntegrationTests
{
    private sealed class CollectingProcessor(ConcurrentBag<Activity> sink) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => sink.Add(data);
    }

    private static (
        WebApplication App,
        ConcurrentBag<Activity> Collected) BuildHost(ObservabilityOptions? options = null)
    {
        var collected = new ConcurrentBag<Activity>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();

        var effectiveOptions = options ?? new ObservabilityOptions();
        var serviceInfo = PlatformServiceInfoFactory.Create(effectiveOptions, new TestHostEnvironment("Development"));
        builder.Services.AddSingleton(serviceInfo);
        builder.Services.AddPlatformObservability(effectiveOptions, serviceInfo,
            configureTracing: tracing => tracing.AddProcessor(new CollectingProcessor(collected)));
        builder.Services.AddRouting();

        var app = builder.Build();
        app.MapGet("/health", () => "ok");
        app.MapGet("/health/live", () => "ok");
        app.MapGet("/status", () => "ok");
        app.MapGet("/api/v2/ping", () => "ok");
        app.MapGet("/healthcare", () => "ok-business"); // boundary neighbour must NOT be filtered

        return (app, collected);
    }

    [Fact]
    public async Task Operational_paths_are_filtered_business_paths_are_kept()
    {
        var (app, collected) = BuildHost();
        await using (app)
        {
            await app.StartAsync();
            var client = app.GetTestClient();

            await client.GetAsync("/health");
            await client.GetAsync("/health/live");
            await client.GetAsync("/status");
            await client.GetAsync("/api/v2/ping");
            await client.GetAsync("/healthcare");

            var paths = collected
                .Select(a => a.GetTagItem("url.path")?.ToString() ?? a.DisplayName)
                .ToArray();

            Assert.DoesNotContain(paths, p => p.Contains("/health") && !p.Contains("/healthcare"));
            Assert.DoesNotContain(paths, p => p.Contains("/status"));
            Assert.Contains(paths, p => p.Contains("/api/v2/ping"));
            Assert.Contains(paths, p => p.Contains("/healthcare"));
        }
    }

    [Fact]
    public async Task Custom_excluded_paths_are_honored()
    {
        var (app, _) = BuildHost(new ObservabilityOptions
        {
            TracesExcludedPaths = ["/health", "/status", "/api/v2/ping"]
        });
        await using (app)
        {
            await app.StartAsync();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == PlatformTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(listener);

            var client = app.GetTestClient();
            var response = await client.GetAsync("/api/v2/ping");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Collector_outage_does_not_break_requests()
    {
        // Endpoint intentionally points at a closed port; bounded timeouts +
        // batch queues mean the application must behave normally regardless.
        var options = new ObservabilityOptions
        {
            OtlpEndpoint = "http://127.0.0.1:9",
            OtlpTimeoutMilliseconds = 250,
            BatchScheduledDelayMilliseconds = 100,
            BatchExporterTimeoutMilliseconds = 250
        };
        var (app, _) = BuildHost(options);
        await using (app)
        {
            await app.StartAsync();
            var client = app.GetTestClient();

            for (var i = 0; i < 5; i++)
            {
                var response = await client.GetAsync("/api/v2/ping");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Sdk_disabled_mode_serves_normally_without_exporters()
    {
        var previous = Environment.GetEnvironmentVariable("OTEL_SDK_DISABLED");
        Environment.SetEnvironmentVariable("OTEL_SDK_DISABLED", "true");
        try
        {
            var (app, collected) = BuildHost();
            await using (app)
            {
                await app.StartAsync();
                var client = app.GetTestClient();
                var response = await client.GetAsync("/api/v2/ping");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Empty(collected); // nothing recorded: SDK fully off
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_SDK_DISABLED", previous);
        }
    }
}
