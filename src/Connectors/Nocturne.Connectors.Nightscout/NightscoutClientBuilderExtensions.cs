using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Nightscout.Services;

namespace Nocturne.Connectors.Nightscout;

public static class NightscoutClientBuilderExtensions
{
    /// <summary>
    ///     Shows each request as <see cref="NightscoutAddress.ShownRequest"/> in the client's telemetry
    ///     (<see cref="HttpClientTelemetryExtensions.ShowInTelemetry"/>), since a site's path can be its
    ///     credential (see <see cref="NightscoutAddress"/>).
    /// </summary>
    /// <remarks>
    ///     Added after the connector client's handlers, so it marks every hop the link-local guard
    ///     follows as well as the first request.
    /// </remarks>
    public static IHttpClientBuilder KeepNightscoutPathOutOfTelemetry(this IHttpClientBuilder builder) =>
        builder.ShowInTelemetry(NightscoutAddress.ShownRequest);
}
