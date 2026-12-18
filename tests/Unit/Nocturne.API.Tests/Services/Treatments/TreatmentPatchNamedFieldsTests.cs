using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>A PATCH changes the treatment fields it names and nothing else.</summary>
[Trait("Category", "Unit")]
public class TreatmentPatchNamedFieldsTests
{
    private static Treatment PreBolusCarbHalf() => new()
    {
        Id = "5f0c00000000000000000001",
        LegacyId = "legacy-carb",
        RecordId = Guid.Parse("0197f3a0-0000-7000-8000-000000000001"),
        PreBolusMealId = "meal-1",
        Mills = 1700000000000,
        UtcOffset = 0,
        EventType = "Carb Correction",
        Carbs = 20,
        Notes = "before",
    };

    private static Treatment DerivedDurationTempBasal() => new()
    {
        Id = "5f0c00000000000000000002",
        LegacyId = "legacy-temp",
        RecordId = Guid.Parse("0197f3a0-0000-7000-8000-000000000002"),
        DeliveredRate = 1.5,
        Mills = 1700000000000,
        UtcOffset = 0,
        EventType = "Temp Basal",
        Insulin = 1,
        Rate = 2,
        Notes = "before",
    };

    public static TheoryData<string> Records() => new() { nameof(PreBolusCarbHalf), nameof(DerivedDurationTempBasal) };

    private static Treatment Stored(string factory) =>
        factory == nameof(PreBolusCarbHalf) ? PreBolusCarbHalf() : DerivedDurationTempBasal();

    private static Treatment Patch(Treatment stored, string patch)
    {
        using var body = JsonDocument.Parse(patch);
        TreatmentService.ApplyJsonPatch(stored, body.RootElement,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
        return stored;
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void APatchChangesOnlyTheFieldsItNames(string factory)
    {
        var stored = Stored(factory);
        var before = stored.ShallowCopy();

        Patch(stored, """{"notes":"after"}""");

        stored.Should().BeEquivalentTo(before, options => options.Excluding(t => t.Notes));
        stored.Notes.Should().Be("after");
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void ANullInAPatchClearsOnlyTheFieldItNames(string factory)
    {
        var stored = Stored(factory);
        var before = stored.ShallowCopy();

        Patch(stored, """{"notes":null}""");

        stored.Should().BeEquivalentTo(before, options => options.Excluding(t => t.Notes));
        stored.Notes.Should().BeNull();
    }

    [Fact]
    public void APatchOfInsulinOrRateAloneLeavesADerivedDurationFollowingThem()
    {
        var stored = Patch(DerivedDurationTempBasal(), """{"insulin":2}""");
        (stored.HasSetDuration, stored.Duration).Should().Be((false, 60.0));

        stored = Patch(DerivedDurationTempBasal(), """{"rate":4}""");
        (stored.HasSetDuration, stored.Duration).Should().Be((false, 15.0));
    }

    [Fact]
    public void APatchThatNamesDurationSetsOneAndANullOfItDerivesItAgain()
    {
        var stored = Patch(DerivedDurationTempBasal(), """{"duration":45}""");
        (stored.HasSetDuration, stored.Duration).Should().Be((true, 45.0));

        Patch(stored, """{"duration":null}""");
        (stored.HasSetDuration, stored.Duration).Should().Be((false, 30.0));
    }

    [Fact]
    public void APatchThatEchoesTheIdLeavesTheIdTheUrlNamed()
    {
        var stored = Patch(PreBolusCarbHalf(), """{"_id":"somethingelse","notes":"after"}""");

        stored.Id.Should().Be("5f0c00000000000000000001");
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void APatchSanitizesTheTextItSetsAsAV1WriteDoes(string factory)
    {
        const string markup = "<script>alert(1)</script><b>bolus</b>";
        var v1 = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)
            .ProcessTreatment(new Treatment { Notes = markup, EnteredBy = markup });

        var stored = Patch(Stored(factory), $$"""{"notes":"{{markup}}","enteredBy":"{{markup}}"}""");

        (stored.Notes, stored.EnteredBy).Should().Be((v1.Notes, v1.EnteredBy));
        stored.Notes.Should().Be("<b>bolus</b>");
    }

    [Fact]
    public void APatchLeavesTextItDoesNotNameAsStored()
    {
        var stored = PreBolusCarbHalf();
        stored.Reason = "<script>kept</script>";

        Patch(stored, """{"notes":"after"}""");

        stored.Reason.Should().Be("<script>kept</script>");
    }
}
