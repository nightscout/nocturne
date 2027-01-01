using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Nocturne.Core.Constants;

namespace Nocturne.Aspire.Host;

/// <summary>
/// The secrets the stack needs a value for. A configured one always wins, and a publish has no value for any.
/// </summary>
/// <remarks>
/// <para>A generated secret is kept in the AppHost's user secrets, which Aspire does only when asked: the database volume
/// outlives the start that made it, and opens only with the superuser password and the keys of that start.</para>
/// <para>The password of a role that <c>00-init.sh</c> creates is a fixed one in run mode: the volumes made with the
/// values <c>appsettings.example.json</c> gave hold those, so changing one locks those volumes out.</para>
/// </remarks>
internal static class StackSecrets
{
    private static readonly Dictionary<string, string> RunModeDefaults = new(StringComparer.Ordinal)
    {
        [ServiceNames.Parameters.PostgresMigratorPassword] = "dev-migrator-password-change-me",
        [ServiceNames.Parameters.PostgresAppPassword] = "dev-app-password-change-me",
        [ServiceNames.Parameters.PostgresWebPassword] = "dev-web-password-change-me",
    };

    public static IResourceBuilder<ParameterResource> AddGeneratedSecret(
        this IDistributedApplicationBuilder builder, string name, int minLength) =>
        builder.AddParameter(
            name, new GenerateParameterDefault { MinLength = minLength, Special = false }, secret: true, persist: true);

    public static IResourceBuilder<ParameterResource> AddRolePassword(
        this IDistributedApplicationBuilder builder, string name) =>
        builder.ExecutionContext.IsRunMode
            ? builder.AddParameter(name, new FixedDefault(RunModeDefaults[name]), secret: true)
            : builder.AddParameter(name, secret: true);

    /// <summary>
    /// A default rather than a value, so that Aspire looks for a configured one first, in each form of the name it
    /// accepts: a shell cannot export <c>Parameters__postgres-app-password</c>, only the one with underscores.
    /// </summary>
    private sealed class FixedDefault(string value) : ParameterDefault
    {
        public override string GetDefaultValue() => value;

        public override void WriteToManifest(ManifestPublishingContext context) =>
            throw new NotSupportedException("A development password is never published.");
    }
}
