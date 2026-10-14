using Agrovesto.Backend.API.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

[Collection("environment-variables")]
public sealed class ObservabilityOptionsTests : IDisposable
{
    private readonly List<string> _touchedVariables = [];

    private void Set(string name, string? value)
    {
        Environment.SetEnvironmentVariable(name, value);
        _touchedVariables.Add(name);
    }

    public void Dispose()
    {
        foreach (var variable in _touchedVariables)
            Environment.SetEnvironmentVariable(variable, null);
    }

    private static ObservabilityOptions From(IConfiguration configuration, string environmentName = "Production") =>
        ObservabilityOptions.FromConfiguration(configuration, new TestHostEnvironment(environmentName));

    [Fact]
    public void Defaults_disable_exporters_without_endpoints()
    {
        var options = From(new ConfigurationBuilder().Build());

        Assert.False(options.OtlpTracesConfigured);
        Assert.False(options.OtlpMetricsConfigured);
        Assert.False(options.OtlpLogsConfigured);
        Assert.Null(options.ResolveTracesEndpoint());
        Assert.Equal("monitoring-evaluation-api", options.ServiceName);
        Assert.Equal("nomaos", options.ServiceNamespace);
        Assert.Equal("tracecontext,baggage", options.Propagators);
        Assert.Contains("/health", options.TracesExcludedPaths);
        Assert.Contains("/status", options.TracesExcludedPaths);
    }

    [Fact]
    public void Standard_otlp_environment_variables_are_honored()
    {
        Set("OTEL_SERVICE_NAME", "svc-from-env");
        Set("OTEL_SERVICE_NAMESPACE", "ns-from-env");
        Set("OTEL_SERVICE_INSTANCE_ID", "instance-42");
        Set("DEPLOYMENT_ENVIRONMENT", "staging");
        Set("GIT_SHA", "abc123");
        Set("DEPLOYMENT_SLOT", "green");
        Set("OTEL_EXPORTER_OTLP_ENDPOINT", "http://collector:4317");
        Set("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://collector:9999");
        Set("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf");
        Set("OTEL_EXPORTER_OTLP_HEADERS", "authorization=Bearer sentinel-token,x-team=platform");
        Set("OTEL_TRACES_SAMPLER", "parentbased_traceidratio");
        Set("OTEL_TRACES_SAMPLER_ARG", "0.25");
        Set("OTEL_PROPAGATORS", "tracecontext");
        Set("OTEL_METRIC_EXPORT_INTERVAL", "15000");

        var options = From(new ConfigurationBuilder().Build());

        Assert.Equal("svc-from-env", options.ServiceName);
        Assert.Equal("ns-from-env", options.ServiceNamespace);
        Assert.Equal("instance-42", options.InstanceId);
        Assert.Equal("staging", options.Environment);
        Assert.Equal("abc123", options.CommitSha);
        Assert.Equal("green", options.Slot);
        Assert.Equal("http://collector:4317", options.OtlpEndpoint);
        Assert.Equal("http://collector:9999", options.ResolveTracesEndpoint());
        Assert.Equal("http://collector:4317", options.ResolveMetricsEndpoint());
        Assert.True(options.OtlpTracesConfigured);
        Assert.Equal("http/protobuf", options.OtlpProtocol);
        Assert.Equal("parentbased_traceidratio", options.Sampler);
        Assert.Equal(0.25, options.SamplingRatio);
        Assert.Equal("tracecontext", options.Propagators);
        Assert.Equal(15000, options.MetricExportIntervalMilliseconds);

        var headers = options.ParseHeaders();
        Assert.Equal("Bearer sentinel-token", headers["authorization"]);
        Assert.Equal("platform", headers["x-team"]);
    }

    [Fact]
    public void Explicit_configuration_beats_environment_fallback()
    {
        Set("OTEL_SERVICE_NAME", "from-env");
        Set("OTEL_EXPORTER_OTLP_ENDPOINT", "http://env:4317");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Observability:ServiceName"] = "from-config",
                ["Observability:OtlpEndpoint"] = "http://config:4317"
            })
            .Build();

        var options = From(configuration);

        Assert.Equal("from-config", options.ServiceName);
        Assert.Equal("http://config:4317", options.OtlpEndpoint);
    }

    [Fact]
    public void Log_level_env_var_wins_over_configuration()
    {
        Set("LOG_LEVEL", "Warning");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Observability:MinimumLevel"] = "Debug"
            })
            .Build();

        Assert.Equal("Warning", From(configuration).MinimumLevel);
    }

    [Fact]
    public void Log_file_path_env_var_enables_file_logging()
    {
        Set("LOG_FILE_PATH", "logs/test-.log");
        var options = From(new ConfigurationBuilder().Build());
        Assert.True(options.FileLoggingEnabled);
        Assert.Equal("logs/test-.log", options.LogFilePath);
        Assert.Equal(7, options.RetainedFileCountLimit);
    }

    [Fact]
    public void Signal_specific_endpoints_override_general_endpoint()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Observability:OtlpEndpoint"] = "http://general:4317",
                ["Observability:OtlpMetricsEndpoint"] = "http://metrics:4317",
                ["Observability:OtlpLogsEndpoint"] = "http://logs:4317"
            })
            .Build();

        var options = From(configuration);
        Assert.False(options.OtlpLogsEnabled); // still requires explicit opt-in
        Assert.False(options.OtlpLogsConfigured);
        Assert.Equal("http://general:4317", options.ResolveTracesEndpoint());
        Assert.Equal("http://metrics:4317", options.ResolveMetricsEndpoint());
        Assert.Equal("http://logs:4317", options.ResolveLogsEndpoint());
    }

    [Fact]
    public void Sdk_disabled_parses_canonical_values()
    {
        Set("OTEL_SDK_DISABLED", "true");
        Assert.True(ObservabilityOptions.IsSdkDisabled());
        Set("OTEL_SDK_DISABLED", "1");
        Assert.True(ObservabilityOptions.IsSdkDisabled());
        Set("OTEL_SDK_DISABLED", "false");
        Assert.False(ObservabilityOptions.IsSdkDisabled());
        Set("OTEL_SDK_DISABLED", null);
        Assert.False(ObservabilityOptions.IsSdkDisabled());
    }

    [Fact]
    public void Sampling_ratio_is_clamped()
    {
        Set("OTEL_TRACES_SAMPLER_ARG", "3.5");
        Assert.Equal(1.0, From(new ConfigurationBuilder().Build()).SamplingRatio);

        Set("OTEL_TRACES_SAMPLER_ARG", "-2");
        Assert.Equal(0.0, From(new ConfigurationBuilder().Build()).SamplingRatio);
    }
}

/// <summary>Minimal IHostEnvironment test double.</summary>
public sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "me-tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } =
        new PhysicalFileProvider(AppContext.BaseDirectory);
}

[CollectionDefinition("environment-variables", DisableParallelization = true)]
public sealed class EnvironmentVariableCollection;
