using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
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
#pragma warning disable RS0030 // The value it is given is the configured one.
        builder
            .AddParameter(
                ServiceNames.Parameters.PostgresUsername,
                builder.Configuration.ParameterOr(ServiceNames.Parameters.PostgresUsername, ServiceNames.Defaults.PostgresUsername),
                secret: false)
#pragma warning restore RS0030
            .WithPublishMetadata("PostgreSQL bootstrap username", defaultValue: ServiceNames.Defaults.PostgresUsername);

    public static string DatabaseName(this IDistributedApplicationBuilder builder) =>
        builder.Configuration.ParameterOr(ServiceNames.Parameters.PostgresDatabase, ServiceNames.Defaults.PostgresDatabase);
}
