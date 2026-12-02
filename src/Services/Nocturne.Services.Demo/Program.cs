using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;

namespace Nocturne.Services.Demo;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Add service defaults (health checks, OpenTelemetry, etc.)
        builder.AddServiceDefaults();

        // Configure demo mode settings
        var demoModeSection = builder.Configuration.GetSection("DemoMode");
        if (!demoModeSection.Exists())
        {
            demoModeSection = builder.Configuration.GetSection("Parameters:DemoMode");
        }

        builder.Services.Configure<DemoModeConfiguration>(demoModeSection);

        builder.Services.TryAddSingleton(TimeProvider.System);
        // The realtime ticks run in this host's zone. The API seeds the backfill in the demo tenant's
        // patient-record zone, so the two agree only while that zone is unset or equal to this one.
        builder.Services.AddSingleton<DemoClock>(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            return new DemoClock(time, time.LocalTimeZone);
        });
        builder.Services.AddSingleton<IDemoDataGenerator, DemoDataGenerator>();

        // Register demo settings generator
        builder.Services.AddSingleton<DemoSettingsGenerator>(sp =>
        {
            var config = sp.GetRequiredService<IOptions<DemoModeConfiguration>>().Value;
            return new DemoSettingsGenerator(config, sp.GetRequiredService<TimeProvider>());
        });

        // Configure HTTP clients for API communication
        var apiUrl = builder.Configuration["DemoService:ApiUrl"] ?? "http://localhost:5000";
        var demoHost = builder.Configuration["DemoService:DemoHost"] ?? "demo.localhost";
        var instanceKey = builder.Configuration["DemoService:InstanceKey"] ?? "";
        var instanceKeyHash = !string.IsNullOrEmpty(instanceKey)
            ? Nocturne.Connectors.Core.Utilities.HashUtils.Sha256Hex(instanceKey)
            : "";

        builder.Services.AddHttpClient("DemoAdmin", client =>
        {
            client.BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/");
            // The full server-side seed (90 days of glucose, treatments, and
            // device status through the ingestion services) runs inside one
            // request.
            client.Timeout = TimeSpan.FromMinutes(20);
            if (!string.IsNullOrEmpty(instanceKeyHash))
            {
                client.DefaultRequestHeaders.Add("X-Instance-Key", instanceKeyHash);
                // Declare this as a genuine service call so the API honors the key.
                client.DefaultRequestHeaders.Add("X-Instance-Service", "nocturne-demo");
            }
        });

        builder.Services.AddHttpClient("DemoTenant", client =>
        {
            client.BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/");
            client.DefaultRequestHeaders.Host = demoHost;
            client.Timeout = TimeSpan.FromMinutes(5);
            if (!string.IsNullOrEmpty(instanceKeyHash))
            {
                client.DefaultRequestHeaders.Add("X-Instance-Key", instanceKeyHash);
                // Declare this as a genuine service call so the API honors the key.
                client.DefaultRequestHeaders.Add("X-Instance-Service", "nocturne-demo");
            }
        });

        // Register the API client
        builder.Services.AddSingleton<DemoApiClient>();

        // Register the hosted service for continuous data generation
        builder.Services.AddHostedService<DemoDataHostedService>();

        // Add custom health check that can be controlled
        builder.Services.AddSingleton<DemoServiceHealthCheck>();
        builder
            .Services.AddHealthChecks()
            .AddCheck<DemoServiceHealthCheck>("demo-service", tags: ["live"]);

        var app = builder.Build();

        app.MapDefaultEndpoints();

        // Map lifecycle endpoints
        app.MapPost("/provision", async (DemoApiClient apiClient, CancellationToken ct) =>
        {
            var state = await apiClient.ProvisionAsync(ct);
            return state != null
                ? Results.Ok(state)
                : Results.Problem("Failed to provision demo tenant");
        });

        app.MapPost("/pause", (IServiceProvider sp, TimeProvider time) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            hostedService.Pause();
            return Results.Ok(new { state = hostedService.State.ToString(), timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapPost("/resume", (IServiceProvider sp, TimeProvider time) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            hostedService.Resume();
            return Results.Ok(new { state = hostedService.State.ToString(), timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapPost("/stop", (IServiceProvider sp, TimeProvider time) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            hostedService.Stop();
            return Results.Ok(new { state = hostedService.State.ToString(), timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapPost("/wipe", async (IServiceProvider sp, TimeProvider time, CancellationToken ct) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            await hostedService.WipeAsync(ct);
            return Results.Ok(new { message = "Demo data wiped", timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapPost("/reconfigure", async (IServiceProvider sp, TimeProvider time, CancellationToken ct) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            var outcome = await hostedService.ReconfigureAsync(ct);
            return DemoRegenerationResults.For(outcome, () => new { message = "Demo data reconfigured", state = hostedService.State.ToString(), timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapPost("/regenerate", async (IServiceProvider sp, TimeProvider time, CancellationToken ct) =>
        {
            var hostedService = GetDemoHostedService(sp);
            if (hostedService == null)
                return Results.Problem("Demo data hosted service not found");

            var outcome = await hostedService.RegenerateDataAsync(ct);
            return DemoRegenerationResults.For(outcome, () => new { message = "Demo data regeneration triggered", timestamp = time.GetUtcNow().UtcDateTime });
        });

        app.MapGet("/status", (IServiceProvider sp, IDemoDataGenerator generator) =>
        {
            var hostedService = GetDemoHostedService(sp);
            return Results.Ok(new
            {
                service = "Demo Data Service",
                version = "2.0.0",
                state = hostedService?.State.ToString() ?? "Unknown",
                isGenerating = generator.IsRunning,
                configuration = generator.GetConfiguration(),
            });
        });

        // Endpoint to get UI settings configuration (demo mode data for frontend settings pages)
        app.MapGet("/ui-settings", (DemoSettingsGenerator settingsGenerator) =>
        {
            var settings = settingsGenerator.GenerateSettings();
            return Results.Ok(settings);
        });

        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogInformation("Starting Demo Data Service (HTTP-only mode)...");

        await app.RunAsync();
    }

    private static DemoDataHostedService? GetDemoHostedService(IServiceProvider sp)
    {
        return sp.GetServices<IHostedService>()
            .OfType<DemoDataHostedService>()
            .FirstOrDefault();
    }
}
