using System.Reflection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Constants;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The rule that tells a connector's record from another's reads two things every connector declares: its data
/// source id and the prefix of the keys it builds. A connector the rule would miss has its linked meals split
/// by the correlation id repair.
/// </summary>
public class ConnectorWrittenRowsTests
{
    private static readonly IReadOnlyList<ConnectorRegistrationAttribute> Registrations = Directory
        .GetFiles(AppContext.BaseDirectory, "Nocturne.Connectors.*.dll")
        .SelectMany(file => Assembly.LoadFrom(file).GetTypes())
        .Select(ConnectorRegistrationAttribute.Find)
        .OfType<ConnectorRegistrationAttribute>()
        .ToList();

    [Fact]
    public void Every_connector_data_source_id_ends_with_the_suffix_the_rule_reads()
    {
        Registrations.Should().NotBeEmpty();
        Registrations.Select(r => r.DataSourceId).Should().OnlyContain(id => id.EndsWith(ConnectorWrittenRows.DataSourceSuffix, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_connector_key_prefix_is_its_data_source_id_or_one_the_rule_lists()
    {
        foreach (var registration in Registrations)
            (registration.LegacyIdPrefix == registration.DataSourceId
                || ConnectorWrittenRows.DeclaredLegacyIdPrefixes.Contains(registration.LegacyIdPrefix))
                .Should().BeTrue("{0} builds its keys from '{1}'", registration.DataSourceId, registration.LegacyIdPrefix);
    }

    [Fact]
    public void Every_prefix_the_rule_lists_is_one_a_connector_declares()
    {
        var declared = Registrations.Select(r => r.LegacyIdPrefix).ToHashSet();

        ConnectorWrittenRows.DeclaredLegacyIdPrefixes.Should().OnlyContain(prefix => declared.Contains(prefix));
    }
}
