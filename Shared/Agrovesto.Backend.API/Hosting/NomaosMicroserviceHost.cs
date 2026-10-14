using Agrovesto.Backend.API.Configuration;
using Agrovesto.Backend.API.Controllers;
using Agrovesto.Backend.API.Extensions;
using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.API.Observability;
using Agrovesto.Backend.Infrastructure;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Entities.Common;
using Agrovesto.Backend.Infrastructure.ExternalServices.Outbox;
using Agrovesto.Backend.Infrastructure.Logic.Services;
using Amazon;
using Amazon.SimpleNotificationService;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace Agrovesto.Backend.API.Hosting;

public static class NomaosMicroserviceHost
{
    public static WebApplication Build(
        string[] args,
        string serviceName,
        IEnumerable<string> controllerTypeNames,
        IReadOnlyDictionary<string, ISet<string>>? actionAllowLists = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddEnvironmentVariables(prefix: "NOMAOS_");

        // ------------------------------------------------------------------
        // 1. Configuration sources: Vault KV is added LAST so it wins over
        //    appsettings + environment (documented precedence contract).
        //    An early JSON bootstrap logger captures every startup failure
        //    in the same machine-parseable shape the collector expects.
        // ------------------------------------------------------------------
        var bootstrapInfo = PlatformServiceInfoFactory.Create(
            ObservabilityOptions.FromConfiguration(builder.Configuration, builder.Environment),
            builder.Environment);
        var bootstrapLogger = PlatformLogger.CreateBootstrapLogger(bootstrapInfo);

        try
        {
            builder.AddVaultConfigurationIfEnabled(bootstrapLogger);

            // --------------------------------------------------------------
            // 2. Observability: single Serilog JSON pipeline (framework +
            //    app logs, no duplicate plain-text providers) and, where
            //    configured, OpenTelemetry. Service identity is resolved
            //    AFTER Vault so Vault-sourced OTEL/configuration is honored.
            // --------------------------------------------------------------
            var observability = ObservabilityOptions.FromConfiguration(builder.Configuration, builder.Environment);
            var serviceInfo = PlatformServiceInfoFactory.Create(observability, builder.Environment);
            builder.Services.AddSingleton(serviceInfo);

            bootstrapLogger = PlatformLogger.CreateBootstrapLogger(serviceInfo, observability.MinimumLevel);
            Log.Logger = bootstrapLogger;

            builder.Logging.ClearProviders(); // single canonical pipeline: Serilog JSON
            builder.Host.UseSerilog((_, _, loggerConfiguration) =>
                PlatformLogger.Configure(loggerConfiguration, observability, serviceInfo));

            // --------------------------------------------------------------
            // 3. Fail fast on missing required configuration (safe,
            //    actionable, names-only errors). Development stays
            //    dependency-free; production never boots half-configured.
            // --------------------------------------------------------------
            PlatformConfigurationValidator.ValidateRequiredConfiguration(builder.Configuration, builder.Environment);

            var allowedControllers = controllerTypeNames.ToHashSet(StringComparer.Ordinal);
            builder.Services.AddDbContext<DataContext>(options =>
                options.UseSqlServer(
                    builder.Configuration.GetConnectionString("DefaultConnection"),
                    sqlOptions =>
                    {
                        sqlOptions.MigrationsAssembly(typeof(NomaosMicroserviceHost).Assembly.GetName().Name);
                        sqlOptions.UseNetTopologySuite();
                    }));

            builder.Services.AddIdentity<User, Role>()
                .AddEntityFrameworkStores<DataContext>()
                .AddDefaultTokenProviders();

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
                        IssuerSigningKey = new SymmetricSecurityKey(
                            Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]
                                ?? throw new InvalidOperationException("Jwt:Key must be configured."))),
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

            builder.Services.AddAppServices(builder.Configuration);
            builder.Services.RemoveAll<IHostedService>();
            builder.Services.Configure<OutboxOptions>(options => options.Source = serviceName);
            builder.Services.AddDefaultAWSOptions(builder.Configuration.GetAWSOptions());
            builder.Services.AddAWSService<IAmazonSimpleNotificationService>();
            builder.Services.AddHostedService<SnsOutboxDispatcher>();
            builder.Services.AddHttpClient();

            // --------------------------------------------------------------
            // 4. Platform operational wiring (registrations AFTER the host's
            //    RemoveAll<IHostedService>() above so nothing is dropped).
            // --------------------------------------------------------------
            builder.Services.AddPlatformObservability(observability, serviceInfo);
            builder.Services.AddPlatformHealthChecks(builder.Configuration, builder.Environment);
            builder.Services.AddPlatformRateLimiting(builder.Configuration);
            builder.Services.AddPlatformForwardedHeaders(builder.Configuration);

            if (observability.OutboxMetricsEnabled)
                builder.Services.AddHostedService<OutboxMetricsCollector>();

            // Request/body limits aligned with the platform's upload budget.
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Limits.MaxRequestBodySize = 50L * 1024 * 1024;
            });
            builder.Services.Configure<FormOptions>(options =>
            {
                options.MultipartBodyLengthLimit = 50L * 1024 * 1024; // 50 MB
            });

            builder.Services.AddControllers()
                .AddApplicationPart(typeof(BaseController).Assembly)
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.FeatureProviders.Add(new AllowedControllerFeatureProvider(allowedControllers));
                })
                .AddMvcOptions(options =>
                {
                    if (actionAllowLists is not null)
                    {
                        options.Conventions.Add(new AllowedActionConvention(actionAllowLists));
                    }
                });
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(options =>
                options.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = $"Nomaos {serviceName} API",
                    Version = "v1"
                }));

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
            }));

            var app = builder.Build();
            app.Logger.LogInformation("Starting {ServiceName}", serviceName);

            // --------------------------------------------------------------
            // 5. Middleware pipeline. Forwarded headers run FIRST so scheme/
            //    client-IP decisions (HTTPS redirection, rate limiting) see
            //    the edge's view. Probe endpoints are never redirected or
            //    rate-limited (they must reach their infra consumers).
            // --------------------------------------------------------------
            app.UseForwardedHeaders();
            app.UsePlatformSecureHeaders();
            if (observability.RequestLoggingEnabled)
            {
                var requestLogPathFilter = new PathExclusionMatcher(observability.TracesExcludedPaths);
                app.UseSerilogRequestLogging(requestLogging =>
                {
                    requestLogging.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
                    {
                        diagnosticContext.Set("requestHost", httpContext.Request.Host.Value);
                        diagnosticContext.Set("requestScheme", httpContext.Request.Scheme);
                    };
                    requestLogging.GetLevel = (httpContext, _, _) =>
                        requestLogPathFilter.IsExcluded(httpContext.Request.Path.Value)
                            ? Serilog.Events.LogEventLevel.Verbose
                            : httpContext.Response.StatusCode >= StatusCodes.Status500InternalServerError
                                ? Serilog.Events.LogEventLevel.Error
                                : Serilog.Events.LogEventLevel.Information;
                });
            }

            app.UseMiddleware<GlobalExceptionMiddleware>();

            // Documentation surface: development-only by default; can be
            // enabled explicitly per environment (Swagger:Enabled).
            var swaggerEnabled = app.Environment.IsDevelopment() ||
                                 app.Configuration.GetValue<bool?>("Swagger:Enabled") == true;
            if (swaggerEnabled)
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            app.UseHttpsRedirection();
            app.UseCors();
            app.UseRateLimiter();
            app.UseAuthentication();
            app.UseAuthorization();

            // --------------------------------------------------------------
            // 6. Operational endpoints (health contract + guarded
            //    status/telemetry demo) replace the previous bare /health.
            // --------------------------------------------------------------
            app.MapPlatformHealthEndpoints();
            app.MapPlatformObservabilityEndpoints();
            app.MapGet("/", () => Results.Ok(new { service = serviceName, status = "healthy" }))
                .AllowAnonymous();
            app.MapControllers();

            return app;
        }
        catch (Exception exception)
        {
            // Early startup/configuration failures are also JSON on stdout.
            bootstrapLogger.Fatal(exception, "Service {ServiceName} failed during startup", serviceName);
            Log.CloseAndFlush();
            throw;
        }
    }

    private sealed class AllowedControllerFeatureProvider(
        ISet<string> allowedControllers) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            for (var index = feature.Controllers.Count - 1; index >= 0; index--)
            {
                if (!allowedControllers.Contains(feature.Controllers[index].FullName!))
                {
                    feature.Controllers.RemoveAt(index);
                }
            }
        }
    }

    private sealed class AllowedActionConvention(
        IReadOnlyDictionary<string, ISet<string>> actionAllowLists) : IApplicationModelConvention
    {
        public void Apply(ApplicationModel application)
        {
            foreach (var controller in application.Controllers)
            {
                if (!actionAllowLists.TryGetValue(controller.ControllerType.FullName!, out var allowedActions))
                {
                    continue;
                }

                for (var index = controller.Actions.Count - 1; index >= 0; index--)
                {
                    if (!allowedActions.Contains(controller.Actions[index].ActionMethod.Name))
                    {
                        controller.Actions.RemoveAt(index);
                    }
                }
            }
        }
    }
}
