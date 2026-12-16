using Agrovesto.Backend.MonitoringEvaluation.API.Hosting;
using Serilog;

// Bootstrap logger: exists before configuration is loaded so anything that happens
// while we pull secrets from Vault (or fail to) is still visible in the console.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console(
        outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] boot: {Message:lj}{NewLine}{Exception}")
    .CreateBootstrapLogger();

try
{
    var app = await MonevalHost.BuildAsync(args);
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "monitoring-evaluation terminated unexpectedly during startup");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
