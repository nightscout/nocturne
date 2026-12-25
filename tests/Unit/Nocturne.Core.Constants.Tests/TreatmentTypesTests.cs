using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

public class TreatmentTypesTests
{
    [Fact]
    public void TempBasalEventTypes_AreTheThreeSpellingsUploadersSend()
    {
        TreatmentTypes.TempBasalEventTypes.Should().BeEquivalentTo(
            "Temp Basal", "Temp Basal Start", "TempBasal");
    }

    [Theory]
    [InlineData("Temp Basal", true)]
    [InlineData(" temp basal start ", true)]
    [InlineData("TEMPBASAL", true)]
    [InlineData("Correction Bolus", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTempBasal_ReadsEverySpellingInAnyCase(string? eventType, bool tempBasal)
    {
        TreatmentTypes.IsTempBasal(eventType).Should().Be(tempBasal);
    }

    [Theory]
    [InlineData(TreatmentTypes.TemporaryOverride, "Temporary Override")]
    [InlineData(TreatmentTypes.TemporaryOverrideCancel, "Temporary Override Cancel")]
    [InlineData(TreatmentTypes.TemporaryTarget, "Temporary Target")]
    [InlineData(TreatmentTypes.TemporaryTargetCancel, "Temporary Target Cancel")]
    [InlineData(TreatmentTypes.Note, "Note")]
    [InlineData(TreatmentTypes.Announcement, "Announcement")]
    [InlineData(TreatmentTypes.Exercise, "Exercise")]
    [InlineData(TreatmentTypes.ExternalInsulin, "External Insulin")]
    [InlineData(TreatmentTypes.Carbs, "Carbs")]
    [InlineData(TreatmentTypes.OpenApsOffline, "OpenAPS Offline")]
    public void EventTypeConstant_IsTheWireValueNightscoutUses(string constant, string wireValue)
    {
        constant.Should().Be(wireValue);
    }
}
