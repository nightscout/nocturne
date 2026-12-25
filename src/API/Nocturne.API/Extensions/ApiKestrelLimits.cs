using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Nocturne.API.Extensions;

/// <summary>Request body limits for direct uploads, kept in step with the public gateway.</summary>
internal static class ApiKestrelLimits
{
    internal static void Configure(KestrelServerOptions options, MinDataRate? minRequestBodyDataRate = null)
    {
        options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
        options.Limits.MinRequestBodyDataRate = minRequestBodyDataRate ?? new MinDataRate(100, TimeSpan.FromSeconds(60));
    }
}
