using System.Reflection;
using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// A connector's id keys its stored configuration and every sync trigger, and its data source id
/// is written on every record it imports. Changing either strands what is already stored, so each
/// is pinned here as a literal rather than read back from the constants that produce it.
/// </summary>
public class ConnectorIdentityTests
{
    private static readonly Dictionary<string, (string ConnectorId, string DataSourceId)> Expected = new()
    {
        ["CareLink"] = ("carelink", "carelink-connector"),
        ["Dexcom"] = ("dexcom", "dexcom-connector"),
        ["Eversense"] = ("eversense", "eversense-connector"),
        ["LibreLinkUp"] = ("librelinkup", "libre-connector"),
        ["Glooko"] = ("glooko", "glooko-connector"),
        ["Gluroo"] = ("gluroo", "gluroo-connector"),
        ["GoogleHealth"] = ("googlehealth", "google-health-connector"),
        ["HomeAssistant"] = ("homeassistant", "home-assistant-connector"),
        ["MyFitnessPal"] = ("myfitnesspal", "myfitnesspal-connector"),
        ["MyLife"] = ("mylife", "mylife-connector"),
        ["Nightscout"] = ("nightscout", "nightscout-connector"),
        ["NocturneRemote"] = ("nocturneremote", "nocturne-remote-connector"),
        ["Oura"] = ("oura", "oura-connector"),
        ["Tandem"] = ("tandem", "tconnectsync-connector"),
        ["Tidepool"] = ("tidepool", "tidepool-connector"),
        ["Twiist"] = ("twiist", "twiist-connector"),
    };

    [Fact]
    public void EveryConnector_KeepsItsStoredIdentity()
    {
        var registered = ConnectorInstallers.Types()
            .Select(t => t.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false))
            .OfType<ConnectorRegistrationAttribute>()
            .DistinctBy(r => r.ConnectorName)
            .ToDictionary(r => r.ConnectorName, r => (r.ConnectorId, r.DataSourceId));

        registered.Should().BeEquivalentTo(Expected);
    }

    /// <summary>A person's edits are kept only on a record <see cref="DataSources.IsConnector"/> knows as a connector's.</summary>
    [Fact]
    public void EveryDataSourceAConnectorStoresUnder_IsKnownAsAConnectors()
    {
        var registrations = ConnectorInstallers.Types()
            .Select(t => t.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false))
            .OfType<ConnectorRegistrationAttribute>();

        registrations.SelectMany(r => r.LegacyDataSourceIds.Append(r.DataSourceId))
            .Should().NotBeEmpty().And.OnlyContain(id => DataSources.IsConnector(id));
        new[] { null, "", DataSources.AndroidAps, DataSources.ManualEntry, DataSources.NightscoutApiImport, DataSources.TidepoolImport }
            .Should().OnlyContain(id => !DataSources.IsConnector(id));
    }

    [Fact]
    public void DocumentationUrls_AreTheRegisteredSetupGuides()
    {
        _ = ConnectorInstallers.Types();
        var urls = Expected.Values.ToDictionary(
            identity => identity.ConnectorId,
            identity => ConnectorMetadataService.GetRegistrationByConnectorId(identity.ConnectorId)?.DocumentationUrl);

        urls.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["carelink"] = null,
            ["dexcom"] = null,
            ["eversense"] = null,
            ["librelinkup"] = null,
            ["glooko"] = null,
            ["gluroo"] = null,
            ["googlehealth"] = "https://getnocturne.dev/docs/data-sources/google-health",
            ["homeassistant"] = null,
            ["myfitnesspal"] = null,
            ["mylife"] = null,
            ["nightscout"] = null,
            ["nocturneremote"] = null,
            ["oura"] = "https://getnocturne.dev/docs/data-sources/oura",
            ["tandem"] = null,
            ["tidepool"] = null,
            ["twiist"] = null,
        });
    }

    /// <summary>A person picks a connector by its description, so it names a pump only if the service carries its data.</summary>
    [Fact]
    public void Descriptions_NameOnlyThePumpsTheServiceCarries()
    {
        var brands = DeviceCatalog.GetAll()
            .Where(device => device is { Category: DeviceCategory.InsulinPump, Pump: not null })
            .SelectMany(device => new[] { device.Name.Split(' ')[0], device.Manufacturer })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var named = ConnectorInstallers.Types()
            .Select(t => t.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false))
            .OfType<ConnectorRegistrationAttribute>()
            .DistinctBy(r => r.ConnectorId)
            .SelectMany(r => brands
                .Where(brand => r.Description.Contains(brand, StringComparison.OrdinalIgnoreCase))
                .Select(brand => (r.ConnectorId, brand)));

        named.Should().BeEquivalentTo(
            [("carelink", "Medtronic"), ("tandem", "t:slim"), ("tandem", "Tandem"), ("twiist", "twiist")]);
    }
}
