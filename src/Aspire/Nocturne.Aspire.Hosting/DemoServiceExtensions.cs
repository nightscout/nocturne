#pragma warning disable ASPIREPIPELINES003 // Experimental container image APIs

using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.Configuration;

namespace Nocturne.Aspire.Hosting;

/// <summary>
/// Options for configuring the Demo Data Service.
/// </summary>
public class DemoServiceOptions
{
    /// <summary>
    /// The HTTP port for the demo service. Default is 0 (dynamic port assignment).
    /// </summary>
    public int Port { get; set; } = 0;

    /// <summary>
    /// The resource name for the demo service. Default is "demo-service".
    /// </summary>
    public string ResourceName { get; set; } = "demo-service";

    /// <summary>
    /// The configuration section path for demo mode settings.
    /// Default is "Parameters:DemoMode".
    /// </summary>
    public string ConfigSection { get; set; } = "Parameters:DemoMode";

    /// <summary>
    /// The host the demo service sends its tenant requests to: the demo tenant's slug on the base domain the API
    /// resolves tenants from. A host under any other domain resolves as the apex, which a stack with one other tenant
    /// serves as that tenant.
    /// </summary>
    public string DemoHost { get; set; } = "demo.localhost";

    /// <summary>
    /// Clears and regenerates the demo data on every start, even when the existing data is fresh.
    /// </summary>
    public bool ClearOnStartup { get; set; }

    /// <summary>
    /// Regenerates the demo data on every start, even when the existing data is fresh.
    /// </summary>
    public bool RegenerateOnStartup { get; set; }

    /// <summary>
    /// Number of days of historical data to backfill. Null leaves the demo service's own default.
    /// </summary>
    public int? BackfillDays { get; set; }

    /// <summary>
    /// Interval in minutes between generated data points. Null leaves the demo service's own default.
    /// </summary>
    public int? IntervalMinutes { get; set; }

    /// <summary>
    /// Interval in minutes between full demo data resets. Set to 0 to disable. Null leaves the demo service's own
    /// default.
    /// </summary>
    public int? ResetIntervalMinutes { get; set; }

    /// <summary>
    /// Interval in minutes between visitor resets of the clinic persona's views and rules. Set to 0 to disable. Null
    /// leaves the demo service's own default.
    /// </summary>
    public int? VisitorResetIntervalMinutes { get; set; }
}

/// <summary>
/// Extension methods for adding the Demo Data Service to an Aspire application.
/// </summary>
public static class DemoServiceExtensions
{
    /// <summary>
    /// Adds the Demo Data Service to the application.
    /// The service generates synthetic glucose data for demonstrations and testing.
    /// </summary>
    /// <typeparam name="TDemoService">The demo service project type (e.g., Projects.Nocturne_Services_Demo).</typeparam>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="api">The API resource that the demo service will reference.</param>
    /// <param name="database">The database resource for the demo service to use.</param>
    /// <param name="instanceKey">
    /// The instance key the demo service presents to the API. The demo admin endpoints
    /// (<c>/api/v4/admin/demo/*</c>) require the <c>platform_admin</c> role, which the instance
    /// key is what yields for a service caller, so without this the service is rejected.
    /// </param>
    /// <param name="configure">Optional configuration action for demo service options.</param>
    /// <returns>The demo service resource builder, or null if demo mode is disabled.</returns>
    public static IResourceBuilder<ProjectResource>? AddDemoService<TDemoService>(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<IResourceWithEndpoints> api,
        IResourceBuilder<IResourceWithConnectionString>? database,
        IResourceBuilder<ParameterResource> instanceKey,
        Action<DemoServiceOptions>? configure = null)
        where TDemoService : IProjectMetadata, new()
    {
        var options = new DemoServiceOptions();
        var apiEnvironment = (IResourceBuilder<IResourceWithEnvironment>)api;

        // Load options from configuration
        var configSection = builder.Configuration.GetSection(options.ConfigSection);
        var enabled = configSection.GetValue<bool>("Enabled", false);

        if (!enabled)
        {
            Console.WriteLine("[Aspire] Demo mode disabled");
            apiEnvironment.WithEnvironment("DemoService__Enabled", "false");
            return null;
        }

        // Apply configuration values
        options.ClearOnStartup = configSection.GetValue("ClearOnStartup", options.ClearOnStartup);
        options.RegenerateOnStartup = configSection.GetValue("RegenerateOnStartup", options.RegenerateOnStartup);
        options.BackfillDays = configSection.GetValue<int?>("BackfillDays");
        options.IntervalMinutes = configSection.GetValue<int?>("IntervalMinutes");
        options.ResetIntervalMinutes = configSection.GetValue<int?>("ResetIntervalMinutes");
        options.VisitorResetIntervalMinutes = configSection.GetValue<int?>("VisitorResetIntervalMinutes");

        // Apply user configuration overrides
        configure?.Invoke(options);

        Console.WriteLine($"[Aspire] Demo mode enabled - adding Demo Data Service on port {(options.Port == 0 ? "dynamic" : options.Port.ToString())}");

        var demoService = builder
            .AddProject<TDemoService>(options.ResourceName)
            .WithHttpEndpoint(port: options.Port, name: "http");

        // Demo service communicates with the API via HTTP, so wait for API availability
        demoService.WaitFor(api);

        // Pass API URL, demo host, and the instance key the demo admin endpoints authenticate on
        demoService
            .WithEnvironment("DemoService__ApiUrl", api.GetEndpoint("http"))
            .WithEnvironment("DemoService__DemoHost", options.DemoHost)
            .WithEnvironment("DemoService__InstanceKey", instanceKey);

        // Pass demo configuration via environment variables
        demoService
            .WithEnvironment("DemoMode__Enabled", "true")
            .WithEnvironment("DemoMode__ClearOnStartup", options.ClearOnStartup.ToString().ToLowerInvariant())
            .WithEnvironment("DemoMode__RegenerateOnStartup", options.RegenerateOnStartup.ToString().ToLowerInvariant());

        WithConfiguredEnvironment(demoService, "DemoMode__BackfillDays", options.BackfillDays);
        WithConfiguredEnvironment(demoService, "DemoMode__IntervalMinutes", options.IntervalMinutes);
        WithConfiguredEnvironment(demoService, "DemoMode__ResetIntervalMinutes", options.ResetIntervalMinutes);
        WithConfiguredEnvironment(
            demoService, "DemoMode__VisitorResetIntervalMinutes", options.VisitorResetIntervalMinutes);

        // API should reference demo service for health monitoring
        apiEnvironment.WithEnvironment("DemoService__Url", demoService.GetEndpoint("http"))
           .WithEnvironment("DemoService__Enabled", "true");

        // Configure multi-arch container build for amd64 and arm64 (supports Mac Apple Silicon)
        demoService.WithContainerBuildOptions(options =>
        {
            options.TargetPlatform = ContainerTargetPlatform.LinuxAmd64 | ContainerTargetPlatform.LinuxArm64;
        });

        demoService.WithDemoCommands();

        return demoService;
    }

    private static void WithConfiguredEnvironment(IResourceBuilder<ProjectResource> demoService, string name, int? value)
    {
        if (value is { } configured)
            demoService.WithEnvironment(name, configured.ToString(CultureInfo.InvariantCulture));
    }
}
