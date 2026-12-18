using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.ServiceDiscovery;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

// Adds common .NET Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/dotnet/aspire/service-defaults
public static class Extensions
{
    public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        builder.AddQuietLogCategoryDefaults();

        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Note: Standard resilience is NOT added globally here because connectors
            // configure their own resilience with longer timeouts suited for external APIs.
            // The default 10-second per-attempt timeout conflicts with connector HTTP calls
            // that may take longer. Services that need standard resilience (e.g., compatibility
            // proxy) add it explicitly via AddStandardResilienceHandler().

            // Turn on service discovery by default
            http.AddServiceDiscovery();
        });

        // Uncomment the following to restrict the allowed schemes for service discovery.
        // builder.Services.Configure<ServiceDiscoveryOptions>(options =>
        // {
        //     options.AllowedSchemes = ["https"];
        // });

        return builder;
    }

    // EF Core logs every executed SQL command at Information, which floods every provider under
    // connector ingest. The HttpClient and Polly categories log each request and attempt.
    private static readonly (string Category, LogLevel Level)[] QuietLogCategoryDefaults =
    [
        ("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning),
        ("System.Net.Http.HttpClient", LogLevel.Warning),
        ("Polly", LogLevel.Warning),
    ];

    // Rule selection lets the last of two equally specific rules win, so these go ahead of the
    // configuration rules and a Logging:LogLevel:<category> setting can still raise them.
    private static IHostApplicationBuilder AddQuietLogCategoryDefaults(
        this IHostApplicationBuilder builder
    )
    {
        builder.Services.Configure<LoggerFilterOptions>(options =>
        {
            for (var i = 0; i < QuietLogCategoryDefaults.Length; i++)
            {
                var (category, level) = QuietLogCategoryDefaults[i];
                options.Rules.Insert(i, new LoggerFilterRule(null, category, level, null));
            }
        });

        return builder;
    }

    private static IHostApplicationBuilder ConfigureOpenTelemetry(
        this IHostApplicationBuilder builder
    )
    {
        var otlpConfigured = builder.Configuration.IsOtlpConfigured();

        var development = builder.Environment.IsDevelopment();

        builder.Logging.ClearProviders();
        if (development || otlpConfigured)
        {
            builder.Logging.AddOpenTelemetry(logging =>
            {
                logging.IncludeFormattedMessage = true;
                logging.IncludeScopes = true;
                logging.AddProcessor(sp =>
                    new RequestPathRedactingLogProcessor(sp.GetService<IRequestPathRedactor>())
                );
                if (development)
                {
                    logging.AddConsoleExporter();
                }
            });
        }
        else
        {
            builder.AddLineConsoleLogging();
        }

        builder
            .Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddMeter("Npgsql");
            })
            .WithTracing(tracing =>
            {
                tracing
                    .AddAspNetCoreInstrumentation()
                    .AddProcessor(sp =>
                        new RequestPathRedactingActivityProcessor(sp.GetService<IRequestPathRedactor>())
                    )
                    // Uncomment the following line to enable gRPC instrumentation (requires the OpenTelemetry.Instrumentation.GrpcNetClient package)
                    //.AddGrpcClientInstrumentation()
                    .AddHttpClientInstrumentation(http =>
                        http.EnrichWithHttpRequestMessage = OutboundDisplayUrl.Apply
                    );
            });

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    // One line per record, with no scopes, for the self-hosted logs that docker and the Home Assistant
    // log page show. The wrapper redacts each record before any formatter, simple or JSON, sees it.
    private static void AddLineConsoleLogging(this IHostApplicationBuilder builder)
    {
        builder.Logging.AddConsole();
        builder.Services.Configure<ConsoleLoggerOptions>(options =>
            options.FormatterName ??= ConsoleFormatterNames.Simple
        );
        builder.Services.Configure<SimpleConsoleFormatterOptions>(options =>
        {
            options.SingleLine = true;
            options.IncludeScopes = false;
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
        });

        var console = builder.Services.Single(d => d.ImplementationType == typeof(ConsoleLoggerProvider));
        builder.Services.Remove(console);
        builder.Services.AddSingleton<ConsoleLoggerProvider>();
        builder.Services.AddSingleton<ILoggerProvider>(sp =>
            new RequestPathRedactingLoggerProvider(
                sp.GetRequiredService<ConsoleLoggerProvider>(),
                sp.GetService<IRequestPathRedactor>()
            )
        );
    }

    public static bool IsOtlpConfigured(this IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

    private static IHostApplicationBuilder AddOpenTelemetryExporters(
        this IHostApplicationBuilder builder
    )
    {
        if (builder.Configuration.IsOtlpConfigured())
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        // Uncomment the following lines to enable the Azure Monitor exporter (requires the Azure.Monitor.OpenTelemetry.AspNetCore package)
        //if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        //{
        //    builder.Services.AddOpenTelemetry()
        //       .UseAzureMonitor();
        //}

        return builder;
    }

    public static IHostApplicationBuilder AddDefaultHealthChecks(
        this IHostApplicationBuilder builder
    )
    {
        builder
            .Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Map health check endpoints for all environments
        // These are required for:
        // 1. Aspire dashboard health monitoring
        // 2. Inter-service health checks (e.g., API checking connector status)
        // 3. Kubernetes/container orchestration liveness/readiness probes
        // Note: For production deployments exposed to the internet, consider
        // adding authentication or restricting access via network policies

        // All health checks must pass for app to be considered ready to accept traffic after starting.
        // AllowAnonymous so the probes stay reachable under a default authorization policy.
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = WriteResponse
        }).AllowAnonymous();

        // Only health checks tagged with the "live" tag must pass for app to be considered alive
        app.MapHealthChecks(
            "/alive",
            new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") }
        ).AllowAnonymous();

        return app;
    }

    private static Task WriteResponse(Microsoft.AspNetCore.Http.HttpContext context, HealthReport result)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var options = new System.Text.Json.JsonWriterOptions
        {
            Indented = true
        };

        using var stream = new System.IO.MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, options))
        {
            writer.WriteStartObject();
            writer.WriteString("status", result.Status.ToString());
            writer.WriteStartObject("results");
            foreach (var entry in result.Entries)
            {
                writer.WriteStartObject(entry.Key);
                writer.WriteString("status", entry.Value.Status.ToString());
                writer.WriteString("description", entry.Value.Description);
                writer.WriteStartObject("data");
                foreach (var item in entry.Value.Data)
                {
                    writer.WritePropertyName(item.Key);
                    System.Text.Json.JsonSerializer.Serialize(writer, item.Value, item.Value?.GetType() ?? typeof(object));
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        var json = System.Text.Encoding.UTF8.GetString(stream.ToArray());

        return context.Response.WriteAsync(json);
    }
}
