using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Realtime;

[Trait("Category", "Unit")]
public class StorageDocumentEventTests
{
    private static JsonElement OnWire(object doc) =>
        (JsonElement)new StorageDocumentEvent("profile", doc).OnWire(new JsonHubProtocolOptions().PayloadSerializerOptions).Doc;

    [Fact]
    public void A_profile_document_carries_the_ranges_Loop_uploads_as_arrays()
    {
        var profile = JsonSerializer.Deserialize<Profile>(
            """
            {"loopSettings":{"preMealTargetRange":{"minValue":80,"maxValue":90},
             "overridePresets":[{"name":"Run","targetRange":{"minValue":100,"maxValue":110}},{"name":"Plain"}]}}
            """)!;

        var settings = OnWire(profile).GetProperty("loopSettings");

        settings.GetProperty("preMealTargetRange").GetRawText().Should().Be("[80,90]");
        var presets = settings.GetProperty("overridePresets");
        presets[0].GetProperty("targetRange").GetRawText().Should().Be("[100,110]");
        presets[1].TryGetProperty("targetRange", out _).Should().BeFalse();
    }

    [Fact]
    public void An_entry_carries_the_id_of_its_record_beside_the_uploaders()
    {
        var id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");
        var entry = EntryProjection.FromSensorGlucose(
            new SensorGlucose { Id = id, LegacyId = "5f1a2b3c4d5e6f7a8b9c0d1e", Mgdl = 120 });

        var doc = OnWire(entry);

        doc.GetProperty("_id").GetString().Should().Be("5f1a2b3c4d5e6f7a8b9c0d1e");
        doc.GetProperty("recordId").GetString().Should().Be("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");
    }

    [Fact]
    public void A_food_document_carries_the_zeros_it_states_and_no_other()
    {
        var doc = OnWire(new Food { Name = "Water", Carbs = 0 });

        doc.GetProperty("carbs").GetDouble().Should().Be(0);
        doc.TryGetProperty("fat", out _).Should().BeFalse();
    }
}
