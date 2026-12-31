using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// The secret the instance's settings hold for a connector goes with the address those settings name.
/// Run over every shipped connector that takes an address, installed with its <c>CONNECT_*</c> settings.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorInstanceSecretTests
{
    private const string InstanceSecret = "instance-secret";
    private const string InstanceHost = "https://instance.example";

    public static TheoryData<string, string> Addresses()
    {
        var rows = new TheoryData<string, string>();
        foreach (var registration in Registrations([]))
        {
            foreach (var address in AddressesOf(registration.Defaults.GetType()))
                rows.Add(registration.ConnectorName, address.Name);
        }

        return rows;
    }

    [Fact]
    public void EveryConnectorThatTakesAnAddressIsCovered() =>
        Addresses().Select(row => ((string)row[0], (string)row[1])).Should().BeEquivalentTo(new[]
        {
            ("Gluroo", "Url"), ("Gluroo", "RealtimeUrl"),
            ("MyLife", "ServiceUrl"),
            ("Nightscout", "Url"), ("Nightscout", "RealtimeUrl"),
            ("NocturneRemote", "Url"),
        });

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task ASiteThatNamesItsOwnAddressIsNotGivenTheInstancesSecret(string connector, string address)
    {
        var config = await LoadAsync(connector, new() { [address] = "https://mine.example/ns" }, null);

        Value(config, address).Should().Be("https://mine.example/ns");
        Secrets(config).Should().OnlyContain(secret => string.IsNullOrEmpty(secret));
        // Nightscout alone reads a site without a secret, so it runs and the site itself may refuse.
        config.NotSyncingReason.Should().Be(
            connector == "Nightscout" ? null : ConnectorSyncReason.OwnAddressNeedsOwnSecret);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task ASiteThatNamesItsOwnAddressUsesItsOwnSecret(string connector, string address)
    {
        var config = await LoadAsync(connector, new() { [address] = "https://mine.example/ns" }, "my-secret");

        config.Enabled.Should().BeTrue();
        Secrets(config).Should().OnlyContain(secret => secret == "my-secret");
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task ASiteThatKeepsTheInstancesAddressKeepsItsSecret(string connector, string address)
    {
        var instance = InstanceAddress(address);
        foreach (var kept in new[] { null, "", instance, instance + "/", instance.Replace("instance.example", "INSTANCE.example:443") })
        {
            if (kept == "" && address == "Url")
                continue;

            var config = await LoadAsync(connector, kept is null ? [] : new() { [address] = kept }, null);

            config.Enabled.Should().BeTrue();
            Secrets(config).Should().OnlyContain(secret => secret == InstanceSecret, $"the site names '{kept}'");
        }
    }

    [Theory]
    [InlineData("http://instance.example/ServiceUrl")]
    [InlineData("https://instance.example:8443/ServiceUrl")]
    [InlineData("https://instance.example/other")]
    [InlineData("https://instance.example/ServiceUrl?next=1")]
    [InlineData("https://instance.example@mine.example/ServiceUrl")]
    [InlineData("https://instance.example.mine.example/ServiceUrl")]
    [InlineData("not an address")]
    public async Task AnAddressThatOnlyLooksLikeTheInstancesIsTheSitesOwn(string address)
    {
        var config = await LoadAsync("MyLife", new() { ["ServiceUrl"] = address }, null);

        Secrets(config).Should().OnlyContain(secret => string.IsNullOrEmpty(secret));
    }

    [Fact]
    public async Task ASiteThatNamesTheInstancesAddressInAnotherFieldKeepsItsSecret()
    {
        var config = await LoadAsync("Nightscout", new() { ["RealtimeUrl"] = InstanceAddress("Url") }, null);

        Secrets(config).Should().OnlyContain(secret => secret == InstanceSecret);
    }

    [Fact]
    public async Task AnInstanceThatHoldsASecretAndNoAddressSendsItToNoSitesAddress()
    {
        var settings = InstanceSettings();
        settings.Remove("CONNECT_NIGHTSCOUT_URL");

        var config = await LoadAsync("Nightscout", new() { ["Url"] = "https://mine.example" }, null, settings);

        Secrets(config).Should().OnlyContain(secret => string.IsNullOrEmpty(secret));
    }

    [Theory]
    [InlineData("MyLife", "ServiceUrl", "CONNECT_MYLIFE_USERNAME")]
    [InlineData("NocturneRemote", "Url", "CONNECT_NOCTURNE_REMOTE_ACCESS_TOKEN")]
    public async Task ASiteThatLacksMoreThanTheInstancesSecretIsNotSetUp(string connector, string address, string unset)
    {
        var settings = InstanceSettings();
        settings.Remove(unset).Should().BeTrue();

        var config = await LoadAsync(connector, new() { [address] = "https://mine.example" }, null, settings);

        config.NotSyncingReason.Should().Be(ConnectorSyncReason.NotSetUp);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task ASiteOfAServerWithSeveralIsGivenNoneOfItsSettings(string connector, string address)
    {
        var config = await LoadAsync(connector, [], null, severalSites: true);

        Value(config, address).Should().NotBe(InstanceAddress(address));
        Secrets(config).Should().OnlyContain(secret => string.IsNullOrEmpty(secret));
        config.NotSyncingReason.Should().Be(ConnectorSyncReason.ServerSettingsForOneSite);
    }

    private static string InstanceAddress(string address) => $"{InstanceHost}/{address}";

    private static Dictionary<string, string?> InstanceSettings()
    {
        var settings = new Dictionary<string, string?>();
        foreach (var registration in Registrations([]))
        {
            var prefix = ConnectorRegistrationAttribute.DeclaredOn(registration.Defaults.GetType()).EnvironmentPrefix;
            foreach (var property in Marked(registration.Defaults.GetType()))
            {
                var attribute = property.GetCustomAttribute<ConnectorPropertyAttribute>()!;
                if (DelegatedConfigurationGuard.ChoosesDestination(property))
                    settings[attribute.GetFullEnvVarName(prefix)] = InstanceAddress(property.Name);
                else if (attribute.Secret)
                    settings[attribute.GetFullEnvVarName(prefix)] = InstanceSecret;
                else if (attribute.Required)
                    settings[attribute.GetFullEnvVarName(prefix)] = "instance-user";
            }
        }

        return settings;
    }

    private static List<IConnectorRegistration<BaseConnectorConfiguration>> Registrations(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return ConnectorInstallers.Discover()
            .Select(installer =>
            {
                var services = new ServiceCollection();
                installer.Install(services, configuration);
                return services.Select(s => s.ImplementationInstance)
                    .OfType<IConnectorRegistration<BaseConnectorConfiguration>>().Single();
            })
            .Where(registration => AddressesOf(registration.Defaults.GetType()).Any())
            .ToList();
    }

    private static IEnumerable<PropertyInfo> Marked(Type type) =>
        type.GetProperties().Where(p => p.GetCustomAttribute<ConnectorPropertyAttribute>() is not null);

    private static IEnumerable<PropertyInfo> AddressesOf(Type type) =>
        type.GetProperties().Where(DelegatedConfigurationGuard.ChoosesDestination);

    private static object? Value(BaseConnectorConfiguration config, string property) =>
        config.GetType().GetProperty(property)!.GetValue(config);

    private static List<string?> Secrets(BaseConnectorConfiguration config)
    {
        var secrets = Marked(config.GetType())
            .Where(p => p.GetCustomAttribute<ConnectorPropertyAttribute>()!.Secret)
            .Select(p => (string?)p.GetValue(config))
            .ToList();
        secrets.Should().NotBeEmpty();
        return secrets;
    }

    private static Task<BaseConnectorConfiguration> LoadAsync(
        string connector, Dictionary<string, string> site, string? secret, Dictionary<string, string?>? settings = null,
        bool severalSites = false)
    {
        var registration = Registrations(settings ?? InstanceSettings()).Single(r => r.ConnectorName == connector);
        return (Task<BaseConnectorConfiguration>)typeof(ConnectorInstanceSecretTests)
            .GetMethod(nameof(LoadWithAsync), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(registration.Defaults.GetType())
            .Invoke(null, [registration, site, secret, severalSites])!;
    }

    private static async Task<BaseConnectorConfiguration> LoadWithAsync<TConfig>(
        IConnectorRegistration<TConfig> registration, Dictionary<string, string> site, string? secret, bool severalSites)
        where TConfig : BaseConnectorConfiguration, new()
    {
        var stored = site.ToDictionary(s => char.ToLowerInvariant(s.Key[0]) + s.Key[1..], s => (object)s.Value);
        stored["enabled"] = true;
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.LeavesOutInstanceSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(severalSites);
        service.Setup(s => s.GetConfigurationAsync(registration.ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = registration.ConnectorName,
                Configuration = JsonSerializer.SerializeToDocument(stored),
            });
        service.Setup(s => s.GetSecretsAsync(registration.ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(secret is null
                ? []
                : ConnectorConfigurationBinder.SecretKeyNames(typeof(TConfig)).ToDictionary(key => key, _ => secret));

        return await new ConnectorConfigurationLoader<TConfig>(
                registration, service.Object, NullLogger<ConnectorConfigurationLoader<TConfig>>.Instance, TimeProvider.System)
            .LoadForTenantAsync(CancellationToken.None);
    }
}
