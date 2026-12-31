using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Constants;

namespace Nocturne.Aspire.Host;

/// <summary>The passwords of the PostgreSQL roles that <c>00-init.sh</c> creates.</summary>
/// <remarks>
/// A role keeps the password its volume was made with, so in run mode a password nobody configured is a fixed one
/// and not a generated one: every checkout on a machine shares the volume, and a generated password would lock a
/// checkout out of the volume another one made. The values are those <c>appsettings.example.json</c> gave, which the
/// volumes made with that file hold, so changing one locks those out. The published stack has no default.
/// </remarks>
internal static class DatabaseRolePasswords
{
    private static readonly Dictionary<string, string> RunModeDefaults = new(StringComparer.Ordinal)
    {
        [ServiceNames.Parameters.PostgresMigratorPassword] = "dev-migrator-password-change-me",
        [ServiceNames.Parameters.PostgresAppPassword] = "dev-app-password-change-me",
        [ServiceNames.Parameters.PostgresWebPassword] = "dev-web-password-change-me",
    };

    public static IResourceBuilder<ParameterResource> AddRolePassword(
        this IDistributedApplicationBuilder builder, string name)
    {
        if (!builder.ExecutionContext.IsRunMode)
            return builder.AddParameter(name, secret: true);

        var configured = builder.Configuration[$"Parameters:{name}"];
        return builder.AddParameter(
            name, string.IsNullOrEmpty(configured) ? RunModeDefaults[name] : configured, secret: true);
    }
}
