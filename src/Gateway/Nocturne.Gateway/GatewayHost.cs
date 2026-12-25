using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Nocturne.Gateway;

/// <summary>
/// The edge reverse proxy of a self-hosted stack. It replaces the prebuilt YARP container image,
/// which reads only its ReverseProxy, logging and telemetry configuration and never binds
/// Kestrel's (dotnet/yarp#3085), so the request body limits below could not be changed there.
/// Routes and clusters still come from the REVERSEPROXY__* environment that Aspire's AddYarp
/// emits. Once an upstream image carries dotnet/yarp#3086, the AppHost can go back to it.
/// </summary>
/// <remarks>
/// Some routes carry a credential as a path segment, so nothing here may log a request path: the
/// hosting and forwarder categories default to Warning, and the console logger prints no scopes,
/// which hold the path of the request a record belongs to. This host does not take the shared
/// service defaults, whose logging exports scopes. Nor may the gateway export spans without a
/// redactor, as a server span holds the raw path. This host has no exporter, but the prebuilt image
/// has one, which it starts when it gets an <c>OTEL_EXPORTER_OTLP_*</c> variable, and that image
/// cannot load the API's redactor.
/// </remarks>
internal static class GatewayHost
{
    /// <summary>
    /// Kestrel's default is 240 B/s after a 5 s grace period. Kestrel compares the bytes read so
    /// far against this rate times the time spent reading, so a phone whose upload stalls near
    /// the start (radio re-attaching, a switch between Wi-Fi and cellular) was cut off about 5 s
    /// in with a 408. The grace period is how long a body may send nothing at all; 60 s covers
    /// those stalls. After it, 100 B/s still ends a body that has stopped arriving: one that sent
    /// nothing is gone at 60 s, and one that stalls after sending N bytes is gone at most
    /// max(60 s, N/100 s) after it started (other timeouts, such as YARP's activity timeout or a
    /// destination's own, may end it sooner).
    /// </summary>
    internal static readonly MinDataRate MinRequestBodyDataRate =
        new(bytesPerSecond: 100, gracePeriod: TimeSpan.FromSeconds(60));

    /// <summary>
    /// Kestrel's default, set here so it is visible next to the relaxed rate. It bounds how much
    /// a single request may send however slowly it sends it.
    /// </summary>
    internal const long MaxRequestBodySize = 30_000_000;

    /// <summary>
    /// Builds the gateway. <paramref name="minRequestBodyDataRate"/> replaces
    /// <see cref="MinRequestBodyDataRate"/> so a test can end a stopped body without waiting out
    /// the production grace period, and <paramref name="configureLogging"/> runs after the
    /// gateway's logging setup so a test can observe what it logs.
    /// </summary>
    internal static WebApplication Build(
        WebApplicationBuilder builder,
        MinDataRate? minRequestBodyDataRate = null,
        Action<ILoggingBuilder>? configureLogging = null)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(console => console.IncludeScopes = false);
        configureLogging?.Invoke(builder.Logging);
        // Inserted ahead of the configuration rules, so a Logging:LogLevel setting still raises them.
        builder.Services.Configure<LoggerFilterOptions>(options =>
        {
            options.Rules.Insert(0, new LoggerFilterRule(null, "Microsoft.AspNetCore", LogLevel.Warning, null));
            options.Rules.Insert(1, new LoggerFilterRule(null, "Yarp", LogLevel.Warning, null));
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MinRequestBodyDataRate = minRequestBodyDataRate ?? MinRequestBodyDataRate;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBodySize;
        });

        builder.Services.AddServiceDiscovery();
        builder.Services.AddReverseProxy()
            .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
            // Cluster destinations are service names (http://nocturne-api) that resolve
            // through the services__* variables Aspire sets.
            .AddServiceDiscoveryDestinationResolver();

        var app = builder.Build();
        app.MapReverseProxy();
        return app;
    }
}
