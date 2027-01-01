using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Nocturne.Aspire.Host.Publishing;
using Nocturne.Core.Constants;

namespace Nocturne.Aspire.Host;

/// <summary>The bootstrap user and the database of the bundled PostgreSQL.</summary>
/// <remarks>
/// PostgreSQL uses both only when it first fills a data volume. Under another user name that volume refuses the sign-in;
/// under another database name Aspire adds an empty database, without the ownership and grants of the first one.
/// </remarks>
internal static class StackDatabase
{
    public static IResourceBuilder<ParameterResource> AddBootstrapUsername(this IDistributedApplicationBuilder builder) =>
        builder
            .AddParameter(
                ServiceNames.Parameters.PostgresUsername,
                builder.Configuration.ParameterOr(ServiceNames.Parameters.PostgresUsername, ServiceNames.Defaults.PostgresUsername),
                secret: false)
            .WithPublishMetadata("PostgreSQL bootstrap username", defaultValue: ServiceNames.Defaults.PostgresUsername);

    public static string DatabaseName(this IDistributedApplicationBuilder builder) =>
        builder.Configuration.ParameterOr(ServiceNames.Parameters.PostgresDatabase, ServiceNames.Defaults.PostgresDatabase);

    /// <summary>
    /// The configured value of parameter <paramref name="name"/> in each form that Aspire accepts: with hyphens, then with
    /// the underscores a shell needs, an empty one counting as none. Aspire looks for neither when it is given a value.
    /// </summary>
    private static string ParameterOr(this IConfiguration configuration, string name, string otherwise) =>
        configuration[$"Parameters:{name}"] is { Length: > 0 } value ? value
        : configuration[$"Parameters:{name.Replace('-', '_')}"] is { Length: > 0 } exported ? exported
        : otherwise;
}
