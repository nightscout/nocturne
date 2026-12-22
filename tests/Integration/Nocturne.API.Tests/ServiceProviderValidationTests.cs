using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Connectors.Nightscout;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Builds the API's real service registrations with <c>ValidateOnBuild</c> and
/// <c>ValidateScopes</c>, which <c>Program.cs</c> turns on only in Development. A singleton that
/// captures a scoped service, or a registration nothing can construct, fails here in every
/// environment rather than at the first request that reaches it.
/// </summary>
[Trait("Category", "Integration")]
public class ServiceProviderValidationTests(ServiceProviderValidationTests.Database fixture)
    : IClassFixture<ServiceProviderValidationTests.Database>
{
    /// <summary>The database the API starts against; its startup migrations and reconcilers need one.</summary>
    public sealed class Database() : MigratedDatabase("di_validation");

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task TheApiServiceProvider_ValidatesOnBuild(string environment)
    {
        Exception? validation = null;
        var validated = false;

        await using var factory = Api(environment, services =>
        {
            try
            {
                using var provider = services.BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateOnBuild = true,
                    ValidateScopes = true,
                });
            }
            catch (Exception ex)
            {
                validation = ex;
            }

            validated = true;
        });

        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        var realtimeClient = () => ConnectorClientHandler.Guarded(
            handlers, NocturneRemoteConnectorInstaller.RealtimeHttpClientName);
        var nightscoutRealtimeClient = () => ConnectorClientHandler.Guarded(
            handlers, NightscoutConnectorInstaller.RealtimeHttpClientName);
        var unregisteredClient = () => ConnectorClientHandler.Guarded(handlers, "a-name-nobody-registered");

        validated.Should().BeTrue("the registrations were captured from the real program");
        validation.Should().BeNull();
        realtimeClient.Should().NotThrow(
            "the NocturneRemote live listener opens only through a handler it can read as a connector " +
            "client's, so one the real registrations wrap out of reach would leave every site on polling");
        nightscoutRealtimeClient.Should().NotThrow(
            "the Nightscout live listener connects only through a handler it can read as a connector " +
            "client's, so one the real registrations wrap out of reach would leave every site on polling");
        unregisteredClient.Should().Throw<InvalidOperationException>(
            "the real registrations give every client name handlers of their own, and a name nobody " +
            "registered as a connector client has still to read as none");
    }

    /// <summary>
    /// A connector takes some services as optional parameters, which the container leaves null when nothing
    /// registers them. Without the zone services, for example, a sync stores local times as UTC.
    /// </summary>
    [Theory]
    [InlineData(typeof(GlookoConnectorService))]
    [InlineData(typeof(MyFitnessPalConnectorService))]
    public async Task TheApiServiceProvider_FillsEveryServiceAConnectorTakes(Type connector)
    {
        await using var factory = Api("Production", _ => { });
        await using var scope = TenantJobScope.Open(
            factory.Services, new TenantContext(Guid.CreateVersion7(), "di", "DI", true, false), "test:di-validation");

        var service = scope.ServiceProvider.GetRequiredService(connector);

        var taken = connector.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(field => field.FieldType.IsInterface).ToList();
        taken.Select(field => field.FieldType).Should().Contain(typeof(ITherapySettingsResolver));
        taken.Where(field => field.GetValue(service) is null).Select(field => field.Name).Should().BeEmpty();
    }

    private WebApplicationFactory<Program> Api(string environment, Action<IServiceCollection> configure) =>
        new ApiFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting($"ConnectionStrings:{ServiceNames.PostgreSql}", fixture.AppConnectionString);
            builder.UseSetting($"ConnectionStrings:{ServiceNames.PostgreSql}-migrator", fixture.MigratorConnectionString);
            builder.UseSetting("INSTANCE_KEY", "di-validation-instance-key-of-at-least-32-chars");
            builder.UseSetting("BASE_DOMAIN", "localhost");
            builder.UseSetting("DemoService:Enabled", "false");
            builder.ConfigureTestServices(configure);
        });
}
