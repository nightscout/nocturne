using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// The settings schema names the server variable of each setting (<c>x-envVar</c>). Setting that variable has
/// to change the setting, for every connector.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorServerVariableTests
{
    private static Type[] ConfigurationTypes() =>
        [.. ConnectorInstallers.Types()
            .Where(t => ConnectorRegistrationAttribute.Find(t) is not null)
            .DistinctBy(t => t.FullName)];

    private static string[] Names() =>
        [.. ConfigurationTypes().Select(t => ConnectorRegistrationAttribute.DeclaredOn(t).ConnectorName)];

    public static TheoryData<string> Connectors() => new(Names());

    [Fact]
    public void TheSweepFindsTheConnectorsWhosePrefixIsNotTheirName() =>
        Names().Should().HaveCountGreaterThan(12)
            .And.Contain(["GoogleHealth", "HomeAssistant", "NocturneRemote", "LibreLinkUp"]);

    [Theory]
    [MemberData(nameof(Connectors))]
    public void EveryVariableTheSchemaNamesChangesItsSetting(string connector)
    {
        var type = TypeOf(connector);
        var variables = Variables(type);

        variables.Should().NotBeEmpty();
        variables.Where(v => !Changes(type, connector, v.Key, v.Variable))
            .Should().BeEmpty("the settings page tells a person to set each of these");
    }

    [Theory]
    [InlineData("GoogleHealth", "CONNECT_GOOGLEHEALTH_", "CONNECT_GOOGLE_HEALTH_")]
    [InlineData("HomeAssistant", "CONNECT_HOMEASSISTANT_", "CONNECT_HOME_ASSISTANT_")]
    [InlineData("NocturneRemote", "CONNECT_NOCTURNEREMOTE_", "CONNECT_NOCTURNE_REMOTE_")]
    public void AnEarlierNameIsStillReadAndTheDocumentedOneWins(string connector, string earlier, string documented)
    {
        var type = TypeOf(connector);
        foreach (var (key, variable) in Variables(type))
        {
            variable.Should().StartWith(documented);
            Changes(type, connector, key, earlier + variable[documented.Length..]).Should().BeTrue($"{key} was read by it");
        }

        Bind(type, connector, (earlier + "BATCH_SIZE", "11")).BatchSize.Should().Be(11);
        Bind(type, connector, (earlier + "BATCH_SIZE", "11"), (documented + "BATCH_SIZE", "22")).BatchSize.Should().Be(22);
        Bind(type, connector, (earlier + "BATCH_SIZE", "11"), (documented + "BATCH_SIZE", "many")).BatchSize
            .Should().Be(11, "a value that cannot be read sets nothing");
        Bind(type, connector, (earlier + "BATCH_SIZE", "11"), (documented + "BATCH_SIZE", "")).BatchSize
            .Should().Be(11, "an empty value is no setting");
    }

    private static Type TypeOf(string connector) =>
        ConfigurationTypes().Single(t => ConnectorRegistrationAttribute.DeclaredOn(t).ConnectorName == connector);

    private static List<(string Key, string Variable)> Variables(Type type) =>
        [.. ConnectorConfigurationService.GenerateSchemaFromType(type).RootElement.GetProperty("properties").EnumerateObject()
            .Where(p => p.Value.TryGetProperty("x-envVar", out _))
            .Select(p => (p.Name, p.Value.GetProperty("x-envVar").GetString()!))];

    private static bool Changes(Type type, string connector, string key, string variable)
    {
        var property = type.GetProperties().Single(p => p.CanWrite
            && KeyOf(p) == key);
        var before = property.GetValue(Bind(type, connector));
        return !Equals(before, property.GetValue(Bind(type, connector, (variable, OtherThan(before, property.PropertyType)))));
    }

    private static string KeyOf(System.Reflection.PropertyInfo property)
    {
        var name = ((ConnectorPropertyAttribute?)Attribute.GetCustomAttribute(property, typeof(ConnectorPropertyAttribute)))?.GetKeyName()
            ?? property.Name;
        return JsonNamingPolicy.CamelCase.ConvertName(name);
    }

    private static string OtherThan(object? value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(bool))
            return value is true ? "false" : "true";
        if (type.IsEnum)
            return Enum.GetNames(type).First(name => name != value?.ToString());
        return type == typeof(string)
            ? "from-the-server"
            : (Convert.ToDouble(value, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static BaseConnectorConfiguration Bind(Type type, string connector, params (string Name, string Value)[] variables)
    {
        var config = (BaseConnectorConfiguration)Activator.CreateInstance(type)!;
        new ConfigurationBuilder()
            .AddInMemoryCollection(variables.Select(v => KeyValuePair.Create(v.Name, (string?)v.Value)))
            .Build()
            .BindConnectorConfiguration(config, connector);
        return config;
    }
}
