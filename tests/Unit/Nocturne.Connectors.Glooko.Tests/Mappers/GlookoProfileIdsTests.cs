using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// The document id of a pump's settings snapshot: the bare-key pump keeps <c>glooko_{mills}</c>, any other
/// pump's id names it, and the v3 and SSV2 paths agree for one pump and snapshot.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoProfileIdsTests
{
    private const string Source = "glooko-connector";
    private const string PumpA = "pump-a";
    private const string PumpB = "pump-b";
    private const string Instant = "2026-01-10T00:00:00Z";
    private const long InstantMills = 1_768_003_200_000;

    private static readonly GlookoProfileMapper V3 = new(Source, NullLogger.Instance);
    private static readonly GlookoSettingsProfileMapper Ssv2 = new(Source, NullLogger.Instance, TimeProvider.System);

    private static GlookoV3DeviceSettingsResponse V3Response(params string[] pumps) =>
        JsonSerializer.Deserialize<GlookoV3DeviceSettingsResponse>(
            "{\"deviceSettings\":{\"pumps\":{" + string.Join(",", pumps.Select(pump => $$$"""
              "{{{pump}}}":{"{{{Instant}}}":{
                "basalSettings":{"activeBasalProgram":"Default"},
                "pumpProfilesBasal":[{"segments":{"profileName":"Default","current":true,
                  "data":[{"segmentStart":0.0,"duration":24.0,"value":0.8}]}}]}}
              """)) + "}}}")!;

    private static GlookoSsv2PumpSettings Ssv2Snapshot(string pump)
    {
        var snapshot = GlookoSettingsProfileMapperTests.Sample(timestamp: Instant);
        snapshot.PumpGuid = pump;
        return snapshot;
    }

    [Fact]
    public void Two_pumps_with_a_snapshot_at_one_instant_get_two_document_ids()
    {
        var ids = V3.TransformDeviceSettingsToProfiles(V3Response(PumpA, PumpB), GlucoseUnit.MgDl, bareKeyOwner: PumpA)
            .Select(p => p.Id).ToList();

        ids.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void The_bare_key_pump_keeps_the_id_it_has_always_had()
    {
        var profiles = V3.TransformDeviceSettingsToProfiles(V3Response(PumpA, PumpB), GlucoseUnit.MgDl, bareKeyOwner: PumpA);

        profiles.Should().Contain(p => p.Id == $"glooko_{InstantMills}");
        profiles.Should().Contain(p => p.Id == $"glooko_{PumpB}_{InstantMills}");
    }

    [Fact]
    public void Without_a_recorded_owner_a_snapshot_keeps_the_bare_id()
    {
        V3.TransformDeviceSettingsToProfiles(V3Response(PumpA), GlucoseUnit.MgDl).Single().Id.Should().Be($"glooko_{InstantMills}");
        Ssv2.TransformSettingsToProfile([Ssv2Snapshot(PumpA)])!.Id.Should().Be($"glooko_{InstantMills}");
    }

    [Fact]
    public void A_snapshot_that_names_no_pump_keeps_the_bare_id()
    {
        var snapshot = Ssv2Snapshot(PumpA);
        snapshot.PumpGuid = null;

        Ssv2.TransformSettingsToProfile([snapshot], bareKeyOwner: PumpA)!.Id.Should().Be($"glooko_{InstantMills}");
    }

    [Theory]
    [InlineData(PumpA)]
    [InlineData(PumpB)]
    public void The_v3_and_ssv2_paths_give_one_id_for_one_pump_and_snapshot(string pump)
    {
        var v3 = V3.TransformDeviceSettingsToProfiles(V3Response(PumpA, PumpB), GlucoseUnit.MgDl, bareKeyOwner: PumpA)
            .Single(p => p.Id is { } id && (id.Contains(pump) || (pump == PumpA && !id.Contains(PumpB))));
        var ssv2 = Ssv2.TransformSettingsToProfile([Ssv2Snapshot(pump)], bareKeyOwner: PumpA)!;

        ssv2.Id.Should().Be(v3.Id);
    }

    [Fact]
    public void A_sync_that_sends_one_pumps_snapshot_never_carries_the_other_pumps_document_id()
    {
        var both = V3.TransformDeviceSettingsToProfiles(V3Response(PumpA, PumpB), GlucoseUnit.MgDl, bareKeyOwner: PumpA)
            .Select(p => p.Id).ToList();
        var onlyB = Ssv2.TransformSettingsToProfile([Ssv2Snapshot(PumpB)], bareKeyOwner: PumpA)!;

        both.Should().Contain(onlyB.Id);
        onlyB.Id.Should().NotBe($"glooko_{InstantMills}");
    }

    [Fact]
    public void The_first_pump_that_maps_is_the_one_that_claims_the_bare_keys()
    {
        V3.FirstMappedPump(V3Response(PumpB, PumpA)).Should().Be(PumpB);
        Ssv2.MappedPump([Ssv2Snapshot(PumpB)]).Should().Be(PumpB);
    }

    [Fact]
    public void A_pump_with_no_snapshot_or_no_program_does_not_claim_the_bare_keys()
    {
        var unmapped = $"\"empty\":{{}},\"programless\":{{\"{Instant}\":{{}}}}";
        var mapped = $"\"{PumpA}\":{{\"{Instant}\":{{"
            + "\"basalSettings\":{\"activeBasalProgram\":\"Default\"},"
            + "\"pumpProfilesBasal\":[{\"segments\":{\"profileName\":\"Default\",\"current\":true,"
            + "\"data\":[{\"segmentStart\":0.0,\"duration\":24.0,\"value\":0.8}]}}]}}";
        var response = JsonSerializer.Deserialize<GlookoV3DeviceSettingsResponse>(
            "{\"deviceSettings\":{\"pumps\":{" + unmapped + "}}}")!;
        var withPumpA = JsonSerializer.Deserialize<GlookoV3DeviceSettingsResponse>(
            "{\"deviceSettings\":{\"pumps\":{" + unmapped + "," + mapped + "}}}")!;

        V3.FirstMappedPump(response).Should().BeNull();
        V3.FirstMappedPump(withPumpA).Should().Be(PumpA);
    }

    [Fact]
    public void An_ssv2_snapshot_with_no_program_does_not_claim_the_bare_keys()
    {
        var programless = Ssv2Snapshot(PumpA);
        programless.BasalSettings = null;
        programless.BolusSettings = null;

        Ssv2.MappedPump([programless]).Should().BeNull();
    }

    [Fact]
    public void A_response_with_no_pump_has_no_mapped_pump()
    {
        V3.FirstMappedPump(V3Response()).Should().BeNull();
        V3.FirstMappedPump(new GlookoV3DeviceSettingsResponse()).Should().BeNull();
        Ssv2.MappedPump([]).Should().BeNull();
    }
}
