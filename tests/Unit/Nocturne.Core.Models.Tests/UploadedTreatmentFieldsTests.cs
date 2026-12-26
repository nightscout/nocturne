using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>A field kept as it was uploaded is served only while its record still says the same.</summary>
[Trait("Category", "Unit")]
public class UploadedTreatmentFieldsTests
{
    [Theory]
    [InlineData("mg/dL", GlucoseUnit.MgDl, "mg/dL")]
    [InlineData("mg/dL", null, "mg/dL")]
    [InlineData("mmol/L", GlucoseUnit.Mmol, "mmol/L")]
    [InlineData("mg/dL", GlucoseUnit.Mmol, "mmol")]
    [InlineData("mmol/L", GlucoseUnit.MgDl, "mg/dl")]
    [InlineData("stones", GlucoseUnit.MgDl, "mg/dl")]
    [InlineData(null, GlucoseUnit.Mmol, "mmol")]
    public void The_units_of_a_check_are_spelt_as_sent_until_it_is_edited_to_another(string? sent, GlucoseUnit? unit, string served)
    {
        var check = new BGCheck { Units = unit, AdditionalProperties = UploadedGlucoseUnits.AddTo(null, new Treatment { Units = sent }) };

        UploadedGlucoseUnits.Of(check).Should().Be(served);
    }

    [Theory]
    [InlineData(0.7, 0.7)]
    [InlineData(12.4, 12.0)]
    public void The_duration_of_a_bolus_is_its_own_and_whole_unless_its_uploader_sent_it(double stored, double served)
    {
        var bolus = new Bolus
        {
            Insulin = 1,
            Duration = stored,
            AdditionalProperties = BolusUploadedFields.Keep(null, new Treatment { Insulin = 1, DurationOnWire = 0.7 }),
        };
        var treatment = new Treatment { Insulin = 1 };

        BolusUploadedFields.Restore(treatment, bolus);

        treatment.DurationOnWire.Should().Be(served);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void An_edit_keeps_the_boluscalc_of_the_document_it_replaces_when_its_record_never_held_one(
        bool keepsFields, bool holdsOwn, bool kept)
    {
        var edit = new Treatment { Insulin = 1, KeepsUploadedRest = keepsFields, BolusCalc = holdsOwn ? new() { ["cob"] = 1 } : null };
        var replaced = new Treatment { Insulin = 1, BolusCalc = new() { ["cob"] = 4 } };

        UploadedRest.LostBy(edit, replaced).Any(field => field.Key == "boluscalc").Should().Be(kept);
    }

    [Fact]
    public void A_boluscalc_an_edit_takes_away_does_not_come_back_from_the_document_it_replaces()
    {
        var sent = new Treatment { Insulin = 1, BolusCalc = new() { ["cob"] = 4 } };
        var edit = new Treatment { Insulin = 1 };
        UploadedBolusCalc.Restore(edit, UploadedBolusCalc.AddTo(null, sent));
        edit.BolusCalc.Should().NotBeNull();

        edit.BolusCalc = null;

        UploadedRest.LostBy(edit, sent).Should().BeEmpty();
    }

    [Fact]
    public void A_bolus_with_no_duration_has_no_uploaded_one()
    {
        var treatment = new Treatment { Insulin = 2 };

        BolusUploadedFields.Restore(treatment, new Bolus { Insulin = 2 });

        treatment.DurationIsUploaded.Should().BeFalse();
    }

    [Fact]
    public void A_bolus_that_disowns_its_duration_serves_it_whole()
    {
        var bolus = new Bolus
        {
            Insulin = 1,
            Duration = 0.7,
            AdditionalProperties = BolusUploadedFields.Keep(null, new Treatment { Insulin = 1, DurationOnWire = 0.7 }),
        };
        var treatment = new Treatment { Insulin = 1 };

        BolusUploadedFields.DisownDuration(bolus);
        BolusUploadedFields.Restore(treatment, bolus);

        treatment.DurationOnWire.Should().Be(1);
    }

    [Theory]
    [InlineData("Correction Bolus", null)]
    [InlineData("Temp Basal", 3.0)]
    public void A_rate_derived_from_a_dose_is_served_for_a_temp_basal_only(string eventType, double? served)
    {
        var treatment = new Treatment { EventType = eventType, Insulin = 1.5, Duration = 30 };

        treatment.Rate.Should().Be(3);
        (treatment.RateOnWire, treatment.AbsoluteOnWire, treatment.RelativeOnWire).Should().Be((served, served, served));
    }

    [Fact]
    public void A_rate_a_dose_was_sent_with_is_served() =>
        new Treatment { EventType = "Combo Bolus", Insulin = 1, Duration = 60, RelativeOnWire = 0.8, RateOnWire = 0.9 }
            .Should().Match<Treatment>(t => t.RelativeOnWire == 0.8 && t.RateOnWire == 0.9);
}
