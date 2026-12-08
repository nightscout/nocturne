using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Nocturne.Gateway;

/// <summary>
/// The edge reverse proxy of a self-hosted stack. It replaces the prebuilt YARP container image,
/// which reads only its ReverseProxy, logging and telemetry configuration and never binds
/// Kestrel's (dotnet/yarp#3085), so the request body limits below could not be changed there.
/// Routes and clusters still come from the REVERSEPROXY__* environment that Aspire's AddYarp
/// emits. Once an upstream image carries dotnet/yarp#3086, the AppHost can go back to it.
/// </summary>
internal static class GatewayHost
{
    /// <summary>
    /// Kestrel's default is 240 B/s after a 5 s grace period. Kestrel compares the bytes read so
    /// far against this rate times the time spent reading, so a phone whose upload stalls near
    /// the start (radio re-attaching, a switch between Wi-Fi and cellular) was cut off about 5 s
    /// in with a 408. The grace period is how long a body may send nothing at all; 60 s covers
    /// those stalls. After it, 100 B/s still ends a body that has stopped arriving: one that sent
    /// nothing is gone at 60 s, and one that stalls after sending N bytes is gone at most N/100
    /// seconds after it started (other timeouts, such as YARP's activity timeout or a
    /// destination's own, may end it sooner).
    /// </summary>
    internal static readonly MinDataRate MinRequestBodyDataRate =
        new(bytesPerSecond: 100, gracePeriod: TimeSpan.FromSeconds(60));

    /// <summary>
    /// Kestrel's default, set here so it is visible next to the relaxed rate. It bounds how much
    /// a single request may send however slowly it sends it.
    /// </summary>
    internal const long MaxRequestBodySize = 30_000_000;

    /// <param name="builder">The host builder.</param>
    /// <param name="minRequestBodyDataRate">
    /// Replaces <see cref="MinRequestBodyDataRate"/>, so a test can end a stopped body without
    /// waiting out the production grace period.
    /// </param>
    internal static WebApplication Build(
        WebApplicationBuilder builder,
        MinDataRate? minRequestBodyDataRate = null)
    {
        builder.AddServiceDefaults();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MinRequestBodyDataRate = minRequestBodyDataRate ?? MinRequestBodyDataRate;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBodySize;
        });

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
