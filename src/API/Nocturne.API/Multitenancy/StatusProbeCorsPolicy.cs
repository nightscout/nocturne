using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// Lets any web page ask a Nocturne server whether it is answering, so the documentation site can
/// test a reader's own server from the reader's browser. The probe at <see cref="Path"/> returns
/// the product name and version, nothing about a tenant, and answers on every host, whether or not
/// a tenant exists or has finished setup.
/// </summary>
/// <remarks>
/// The policy never allows credentials, so a browser sends no cookie and the response is the same
/// one an anonymous <c>curl</c> gets.
/// </remarks>
public static class StatusProbeCorsPolicy
{
    public const string Name = "StatusProbe";

    public const string Path = "/api/v4/status/probe";

    public static void Configure(CorsPolicyBuilder policy) =>
        policy
            .AllowAnyOrigin()
            .WithMethods("GET");

    public static bool IsProbePath(HttpContext context) =>
        string.Equals(context.Request.Path.Value, Path, StringComparison.OrdinalIgnoreCase);
}
