using Agrovesto.Backend.API.Controllers.V2.Public;
using Agrovesto.Backend.API.Extensions;
using Agrovesto.Backend.Core.Interfaces.Services;
using Agrovesto.Backend.Infrastructure.Logic.Repositories;
using Agrovesto.Backend.Infrastructure.Logic.Repositories.MandEService;
using Agrovesto.Backend.MonitoringEvaluation.API.Persistence;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Common;
using Agrovesto.Backend.Infrastructure.ExternalServices.Outbox;
using Agrovesto.Backend.Infrastructure.Logic.Services;
using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;
using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Amazon;
using Amazon.SimpleNotificationService;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using Serilog;
using System.Security.Claims;
using System.Text;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Hosting;

/// <summary>
/// Composition root for the monitoring-evaluation microservice.
///
/// The shared <c>NomaosMicroserviceHost</c> deliberately stays untouched: this host owns
/// the service-specific wiring (Vault, Serilog, OpenTelemetry, probe endpoints) so that
/// only this service changes when it ships.
/// </summary>
public static class MonevalHost
{
    public const string ServiceName = "monitoring-evaluation";
    public const string ServiceTitle = "Nomaos monitoring-evaluation API";

    /// <summary>
    /// Version reported by /api/v2/m-and-e/status, health payloads, the X-Service-Version
    /// header and the OpenTelemetry resource. CI injects APP_VERSION (semver+sha); the
    /// informational attribute covers local runs.
    /// </summary>
    public static string ServiceVersion { get; } = ResolveVersion();

    /// <summary>Commit the running image was built from, or "unknown" locally.</summary>
    public static string GitSha { get; } =
        Environment.GetEnvironmentVariable("GIT_SHA") ?? "unknown";

    private static string ResolveVersion()
    {
        var configured = Environment.GetEnvironmentVariable("APP_VERSION");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var assembly = typeof(MonevalHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        // Strip the +<sha> build metadata for display.
        if (!string.IsNullOrWhiteSpace(assembly))
        {
            var plus = assembly.IndexOf('+');
            return plus > 0 ? assembly[..plus] : assembly;
        }

        return "0.0.0-local";
    }

    /// <summary>Guards double configuration when tests build several hosts in one process.</summary>
    private static int _telemetryConfigured;

    public static async Task<WebApplication> BuildAsync(string[] args,
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        // ---- Configuration: env vars (NOMAOS_ prefix) -> Vault -> in-memory ----------------
        builder.Configuration.AddEnvironmentVariables(prefix: "NOMAOS_");

        var vaultStarted = System.Diagnostics.Stopwatch.StartNew();
        var vaultOptions = await builder.Configuration.BindAndLoadVaultAsync(builder.Environment);
        StartupTracker.MarkPhase("configuration+vault", vaultStarted.Elapsed);
        builder.Services.AddResolvedVaultOptions(vaultOptions);

        // ---- Logging: Serilog as the single sink pipeline ---------------------------------
        // Fully qualified: the AWS SNS package also exposes a LoggingOptions type.
        builder.Services.Configure<Observability.LoggingOptions>(
            builder.Configuration.GetSection(Observability.LoggingOptions.SectionName));
        ObservabilityExtensions.ConfigureSerilog(builder, ServiceName, ServiceVersion);

        // ---- Observability: OTel traces + metrics, OTLP export -----------------------------
        builder.Services.AddMonevalObservability(builder.Configuration, builder.Environment, ServiceName,
            ServiceVersion);

        // ---- Data access ---------------------------------------------------------------
        var sharedConnectionString = builder.Configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection must point to the shared Nomaos database and be supplied by Vault " +
                "or the NOMAOS_ConnectionStrings__DefaultConnection environment variable.");

        var monevalConnectionString = builder.Configuration.GetConnectionString("MonevalConnection")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:MonevalConnection must point to the dedicated Moneval database. " +
                "Set DB_CONNECTION_STRING in the Moneval runtime environment or the Vault MonevalConnection key.");

        // Identity, token revocation and business/organization authorization remain on
        // the shared Nomaos database. Only M&E-owned records and the Moneval outbox use
        // the dedicated Moneval database.
        builder.Services.AddDbContext<MonevalSharedDataContext>(options =>
            options.UseSqlServer(sharedConnectionString, sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(typeof(Agrovesto.Backend.API.Controllers.BaseController).Assembly.GetName().Name);
                sqlOptions.UseNetTopologySuite();
                sqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null);
                sqlOptions.CommandTimeout(300);
            }));

        // Existing shared services consume DataContext. Resolve that abstraction to the
        // Moneval compatibility subclass so only the required legacy dbo mappings differ.
        builder.Services.AddScoped<DataContext>(services =>
            services.GetRequiredService<MonevalSharedDataContext>());

        builder.Services.AddDbContext<MonevalDataContext>(options =>
            options.UseSqlServer(monevalConnectionString, sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(typeof(MonevalHost).Assembly.GetName().Name);
                sqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null);
                sqlOptions.CommandTimeout(300);
            }));

        builder.Services.AddIdentity<User, Role>()
            .AddEntityFrameworkStores<DataContext>()
            .AddDefaultTokenProviders();

        // ---- Authentication ------------------------------------------------------------
        var jwtKey = builder.Configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("Jwt:Key must be configured (Vault secret key 'Jwt:Key').");

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidAudience = builder.Configuration["Jwt:Audience"],
                    ValidIssuer = builder.Configuration["Jwt:Issuer"],
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                    RoleClaimType = "Roles"
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var tokenId = context.Principal?.FindFirstValue(JwtRegisteredClaimNames.Jti);
                        if (string.IsNullOrEmpty(tokenId))
                        {
                            context.Fail("Token missing jti claim.");
                            return;
                        }

                        var onboardingRepository = context.HttpContext.RequestServices
                            .GetRequiredService<Agrovesto.Backend.Infrastructure.Logic.Repositories.V2.IOnboardingRepository>();
                        if (await onboardingRepository.IsRevokedAsync(tokenId))
                        {
                            context.Fail("Token has been revoked.");
                        }
                    }
                };
            });

        // ---- Shared platform services --------------------------------------------------
        builder.Services.AddAppServices(builder.Configuration);

        // The shared application registrations are retained for identity, tenant and
        // business authorization. Replace only the M&E persistence adapters so those
        // records cannot accidentally be read from or written to the shared database.
        builder.Services.RemoveAll<IMandERepositories>();
        builder.Services.AddScoped<IMandERepositories, MonevalMandERepositories>();
        builder.Services.RemoveAll<IActivityEntryRepository>();
        builder.Services.AddScoped<IActivityEntryRepository, MonevalActivityEntryRepository>();
        builder.Services.RemoveAll<IMandEServiceRepository>();
        builder.Services.AddScoped<IMandEServiceRepository, MonevalMandEServiceRepository>();

        // Moneval's outbox is stored and dispatched in the same dedicated database as
        // its M&E data. The default shared writer/dispatcher would target Nomaosdb.
        builder.Services.RemoveAll<IOutboxWriter>();
        builder.Services.AddScoped<IOutboxWriter, MonevalOutboxWriter>();

        // The shared registration adds background workers that belong to the monolith.
        // This service only runs its own Moneval outbox dispatcher.
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.Configure<OutboxOptions>(options => options.Source = ServiceName);

        var awsOptions = builder.Configuration.GetAWSOptions();
        var regionName = builder.Configuration["AWS:Region"];
        if (!string.IsNullOrWhiteSpace(regionName))
        {
            awsOptions.Region = RegionEndpoint.GetBySystemName(regionName);
        }

        // Credentials must come from the runtime environment (instance role / IRSA), never
        // config. AWSOptions exposes no AccessKey/SecretKey, so the presence of a
        // configured Credentials object is the only signal we can honour.
        if (awsOptions.Credentials is null)
        {
            awsOptions.Credentials = new Amazon.Runtime.InstanceProfileAWSCredentials();
        }

        builder.Services.AddDefaultAWSOptions(awsOptions);
        builder.Services.AddAWSService<IAmazonSimpleNotificationService>();
        builder.Services.AddHostedService<MonevalSnsOutboxDispatcher>();

        // ---- Probes --------------------------------------------------------------------
        AddHealthChecks(builder.Services, builder.Configuration);

        // ---- MVC + Swagger -------------------------------------------------------------
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Agrovesto.Backend.API.Controllers.BaseController).Assembly)
            .ConfigureApplicationPartManager(manager =>
                manager.FeatureProviders.Add(new MonevalControllerFeatureProvider()))
            .AddMvcOptions(options =>
            {
                options.Conventions.Add(new ApiVersionConvention(ServiceVersion));
                options.Conventions.Add(new ControllerApiDocumentationConvention(ServiceTitle, ServiceVersion));
            });
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = ServiceTitle,
                Version = ServiceVersion,
                Description =
                    "Monitoring & Evaluation datasets, records, formulas and charts. " +
                    "Probes: /api/v2/m-and-e/health/live, /ready, /startup, /uptime, /status, /metrics."
            });

            var xmlFile = $"{typeof(MonevalHost).Assembly.GetName().Name}.xml";
            var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
            if (File.Exists(xmlPath))
            {
                options.IncludeXmlComments(xmlPath);
            }

            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                In = ParameterLocation.Header,
                Description = "Enter a JWT",
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                BearerFormat = "JWT",
                Scheme = "bearer"
            });
            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
                    },
                    Array.Empty<string>()
                }
            });
        });

        // ---- CORS ------------------------------------------------------------------------
        var corsOrigins = builder.Configuration.GetValue<string>("CorsOrigins")?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? [];
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
        {
            if (corsOrigins.Length == 0)
            {
                policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
                return;
            }

            policy.WithOrigins(corsOrigins).AllowAnyMethod().AllowAnyHeader();
            if (builder.Configuration.GetValue<bool>("CorsAllowCredentials"))
            {
                policy.AllowCredentials();
            }
        }));

        configure?.Invoke(builder.Services);

        // ---- Pipeline --------------------------------------------------------------------
        var app = builder.Build();

        if (Interlocked.Exchange(ref _telemetryConfigured, 1) == 0)
        {
            // Enrich every log line with trace_id/span_id and tag the OTel resource.
            ObservabilityExtensions.AttachTelemetryLogging(app);
        }

        if (builder.Configuration.GetValue("Moneval:Serilog:RequestLogging", true))
        {
            app.UseSerilogRequestLogging(options =>
        {
            options.MessageTemplate =
                "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";

            var serviceVersion = ServiceVersion;
            options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
            {
                diagnosticContext.Set("Service", ServiceName);
                diagnosticContext.Set("ServiceVersion", serviceVersion);
                diagnosticContext.Set("TraceId", System.Diagnostics.Activity.Current?.TraceId.ToString());
                diagnosticContext.Set("SpanId", System.Diagnostics.Activity.Current?.SpanId.ToString());

                if (httpContext.Request.Headers.TryGetValue("X-Org-Code", out var orgCode))
                {
                    diagnosticContext.Set("OrganizationCode", orgCode.ToString());
                }

                if (httpContext.User.Identity?.IsAuthenticated == true)
                {
                    diagnosticContext.Set("UserId",
                        httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                        httpContext.User.FindFirstValue(JwtRegisteredClaimNames.Sub));
                }

                diagnosticContext.Set("ClientIp", httpContext.Connection.RemoteIpAddress?.ToString());
            };
            options.GetLevel = (httpContext, elapsed, ex) =>
                contextLogLevel(httpContext, ex) ?? (elapsed > 2_000
                    ? Serilog.Events.LogEventLevel.Warning
                        : Serilog.Events.LogEventLevel.Information);
            });
        }

        app.UseMiddleware<Agrovesto.Backend.Infrastructure.GlobalExceptionMiddleware>();

        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/swagger/v1/swagger.json", $"{ServiceName} v1");
            options.DocumentTitle = ServiceTitle;
        });

        app.UseHttpsRedirection();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();

        // Root-level aliases. The controller exposes the same responses under
        // /api/v2/m-and-e/health*; these plain paths match the platform-wide convention.
        app.MapHealthChecks("/health", HealthCheckEndpoint.MapFilter(_ => true, ServiceName, ServiceVersion));
        app.MapHealthChecks("/health/live",
            HealthCheckEndpoint.MapFilter(_ => false, ServiceName, ServiceVersion));
        app.MapHealthChecks("/health/ready",
            HealthCheckEndpoint.MapFilter(registration =>
                    registration.Tags.Contains(ProbeOptions.DatabaseTag)
                    || registration.Tags.Contains(ProbeOptions.SecretsTag)
                    || registration.Tags.Contains(ProbeOptions.HostTag),
                ServiceName, ServiceVersion));
        app.MapGet("/health/uptime", () => HealthCheckEndpoint.BuildUptime(ServiceName, ServiceVersion));
        app.MapHealthChecks("/health/startup",
            HealthCheckEndpoint.MapFilter(registration => registration.Tags.Contains(ProbeOptions.StartupTag),
                ServiceName, ServiceVersion));

        app.MapControllers();

        return app;
    }

    private static void AddHealthChecks(IServiceCollection services, IConfiguration configuration)
    {
        var healthOptions = configuration.GetSection(ProbeOptions.SectionName)
            .Get<ProbeOptions>() ?? new ProbeOptions();

        services.Configure<ProbeOptions>(configuration.GetSection(ProbeOptions.SectionName));

        var healthChecks = services.AddHealthChecks()
            .AddCheck<DatabaseConnectivityHealthCheck>("database",
                failureStatus: HealthStatus.Unhealthy,
                tags: [ProbeOptions.DatabaseTag, ProbeOptions.CriticalTag],
                timeout: TimeSpan.FromSeconds(healthOptions.DatabaseTimeoutSeconds))
            .AddCheck<VaultSecretAvailabilityHealthCheck>("vault-secrets",
                failureStatus: HealthStatus.Unhealthy,
                tags: [ProbeOptions.SecretsTag, ProbeOptions.CriticalTag],
                timeout: TimeSpan.FromSeconds(5))
            .AddCheck<DiskSpaceHealthCheck>("disk-space",
                failureStatus: HealthStatus.Degraded,
                tags: [ProbeOptions.HostTag],
                timeout: TimeSpan.FromSeconds(2))
            .AddCheck<StartupReadinessHealthCheck>("startup",
                failureStatus: HealthStatus.Unhealthy,
                tags: [ProbeOptions.StartupTag],
                timeout: TimeSpan.FromSeconds(2));

        if (healthOptions.Outbox.Enabled)
        {
            healthChecks.AddCheck<OutboxQueueHealthCheck>("outbox-queue",
                failureStatus: HealthStatus.Degraded,
                tags: [ProbeOptions.DatabaseTag],
                timeout: TimeSpan.FromSeconds(healthOptions.Outbox.TimeoutSeconds));
        }
    }

    private static Serilog.Events.LogEventLevel? contextLogLevel(HttpContext context, Exception? ex)
    {
        if (ex is not null)
        {
            return Serilog.Events.LogEventLevel.Error;
        }

        return context.Response.StatusCode switch
        {
            >= 400 and < 500 => Serilog.Events.LogEventLevel.Warning,
            >= 500 => Serilog.Events.LogEventLevel.Error,
            _ => null
        };
    }
}
