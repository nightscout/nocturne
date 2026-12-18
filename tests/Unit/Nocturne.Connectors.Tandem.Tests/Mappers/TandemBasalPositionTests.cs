using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Mappers;

/// <summary>The sequence number a temp basal id holds reads back, with the pump and the sequence group it counts in.</summary>
public class TandemBasalPositionTests
{
    private static SourcePosition? PositionOf(TandemPumpKey pump, int sequenceGroup, long sequenceNumber)
    {
        var json = new TandemPumpLogJson(sequenceGroup: sequenceGroup).Basal(sequenceNumber, "2026-05-15T10:00:00");
        var ev = TandemEventDecoder.Decode(JsonSerializer.Deserialize<TandemPumpLogEvent>(json)!);
        return TandemBasalMapper.PositionOf(TandemBasalMapper.LegacyIdOf(pump, ev));
    }

    private static readonly TandemPumpKey[] Pumps =
    [
        TandemPumpKey.Bare("1"), new("2", "90556643"), new("3", "90556644"), new("4", "SN-12"), new("5", "SN.12"),
    ];

    [Fact]
    public void Every_id_reads_back_as_its_sequence_number() =>
        Pumps.SelectMany(pump => new[] { 0, 7 }.Select(group => PositionOf(pump, group, 447946)!.Value.At))
            .Should().OnlyContain(at => at == 447946);

    [Fact]
    public void Each_pump_and_sequence_group_is_a_sequence_of_its_own() =>
        Pumps.SelectMany(pump => new[] { 0, 7, 8 }.Select(group => PositionOf(pump, group, 5)!.Value.Sequence))
            .Should().OnlyHaveUniqueItems();

    [Fact]
    public void Two_events_of_one_pump_and_group_are_in_one_sequence() =>
        PositionOf(Pumps[1], 7, 5)!.Value.Sequence.Should().Be(PositionOf(Pumps[1], 7, 6)!.Value.Sequence);

    [Theory]
    [InlineData("tandem_basal_")]
    [InlineData("tandem_basal_7-")]
    [InlineData("tandem_basal_12x")]
    [InlineData("tandem_bolus_12")]
    [InlineData("12")]
    public void An_id_of_another_shape_holds_no_position(string legacyId) =>
        TandemBasalMapper.PositionOf(legacyId).Should().BeNull();
}
