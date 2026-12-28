using Nocturne.API.Services.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>What an edit through v1 or v3, which serve no part given at once, does to a stored extended bolus.</summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerExtendedBolusTests
{
    private static V4Models.Bolus Stored(BolusType? type = BolusType.Dual) => new()
    {
        Insulin = 5,
        Programmed = 6,
        Delivered = 5,
        BolusType = type,
        Duration = 240,
        ImmediateInsulin = 2,
    };

    private static V4Models.Bolus Edited(Treatment edit, V4Models.Bolus? stored)
    {
        var model = TreatmentDecomposer.MapToBolus(edit, correlationId: null);
        TreatmentDecomposer.KeepStoredDelivery(model, edit, stored);
        return model;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dual")]
    public void An_edit_that_states_no_other_delivery_keeps_the_stored_one(string? type)
    {
        var edited = Edited(new Treatment { Insulin = 5, Notes = "edited", BolusType = type }, Stored());

        edited.Should().BeEquivalentTo(Stored(), o => o
            .Including(b => b.BolusType).Including(b => b.Duration).Including(b => b.ImmediateInsulin)
            .Including(b => b.Programmed).Including(b => b.Delivered));
    }

    /// <summary>A duration no uploader sent is served whole, so a client sends back another than the stored one.</summary>
    [Theory]
    [InlineData(240, 240)]
    [InlineData(239.6, 240)]
    public void An_edit_that_sends_back_the_served_duration_keeps_the_stored_delivery(double stored, double served)
    {
        var bolus = Stored();
        bolus.Duration = stored;

        var edited = Edited(new Treatment { Insulin = 5, BolusType = "dual", Duration = served }, bolus);

        (edited.Duration, edited.ImmediateInsulin).Should().Be((stored, 2d));
    }

    [Fact]
    public void An_edit_of_the_amount_drops_what_was_programmed_for_the_old_one()
    {
        var edited = Edited(new Treatment { Insulin = 4 }, Stored());

        (edited.Insulin, edited.Duration, edited.ImmediateInsulin, edited.Programmed, edited.Delivered)
            .Should().Be((4d, 240d, 2d, (double?)null, (double?)null));
    }

    [Theory]
    [InlineData("normal", null)]
    [InlineData("square", 60d)]
    [InlineData(null, 60d)]
    public void An_edit_that_states_another_delivery_is_stored_as_sent(string? type, double? duration)
    {
        var edited = Edited(new Treatment { Insulin = 5, BolusType = type, Duration = duration }, Stored());

        (edited.Duration ?? 0).Should().Be(duration ?? 0);
        edited.ImmediateInsulin.Should().BeNull();
        edited.BolusType.Should().NotBe(BolusType.Dual);
    }

    /// <summary>One stored before its extended part was is read again, and any other keeps what it was stamped with.</summary>
    [Fact]
    public void TheExtendedPartChangesTheUpstreamFingerprint()
    {
        static string Of(string eventType, double? relative) => TreatmentDecomposer.UpstreamFingerprint(
            new Treatment { EventType = eventType, Insulin = 1, Relative = relative, Duration = 60 });

        Of("Combo Bolus", 1).Should().NotBe(Of("Combo Bolus", null)).And.NotBe(Of("Combo Bolus", 2));
        Of("Meal Bolus", 1).Should().Be(Of("Meal Bolus", null));
    }
}
