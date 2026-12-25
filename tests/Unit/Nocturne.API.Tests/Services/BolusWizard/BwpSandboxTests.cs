using Nocturne.API.Services.BolusWizard;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.BolusWizard;

/// <summary>The preview over the sandbox the API builds, in mg/dl.</summary>
public class BwpSandboxTests
{
    private const long Minute = 60_000;
    private const long Now = 1_750_000_200_000;
    private static readonly BwpProfile Profile = new(Sensitivity: 50, LowTarget: 100, HighTarget: 120, ScheduledBasal: 1);

    [Fact]
    public void AnOutcomeAboveTheHighTarget_NeedsInsulinDownToThatTarget()
    {
        // 200 - 1 U * 50 = 150, 30 above the target: 0.6 U. On top of 1 U/h that is
        // (0.5 + 0.6) / 0.5 over half an hour and (1 + 0.6) / 1 over an hour.
        var preview = Preview(mgdl: 200, iob: 1);

        Assert.Equal((50, 150), (preview.Effect, preview.Outcome));
        Assert.Equal(0.6, preview.BolusEstimate, 9);
        Assert.Equal((120, "above high"), (preview.AimTarget, preview.AimTargetString));
        Assert.Equal((220, 160), (preview.TempBasalAdjustment!.ThirtyMin, preview.TempBasalAdjustment.OneHour));
        Assert.False(preview.BelowLowTarget);
    }

    [Fact]
    public void AnOutcomeBelowTheLowTarget_NeedsLessInsulinUpToThatTarget()
    {
        // 90 - 0.5 U * 50 = 65, 35 below the target: -0.7 U.
        var preview = Preview(mgdl: 90, iob: 0.5);

        Assert.Equal(-0.7, preview.BolusEstimate, 9);
        Assert.Equal((100, "below low"), (preview.AimTarget, preview.AimTargetString));
        Assert.Equal((-40, 30), (preview.TempBasalAdjustment!.ThirtyMin, preview.TempBasalAdjustment.OneHour));
        Assert.True(preview.BelowLowTarget);
    }

    [Fact]
    public void AGlucoseInTargetThatInsulinWillTakeLow_IsNotBelowTargetNow()
    {
        var preview = Preview(mgdl: 110, iob: 1);

        Assert.Equal(-0.8, preview.BolusEstimate, 9);
        Assert.False(preview.BelowLowTarget);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(120)]
    public void AnOutcomeOnATarget_NeedsNoChange(int mgdl)
    {
        var preview = Preview(mgdl, iob: 0);

        Assert.Equal(0, preview.BolusEstimate);
        Assert.Null(preview.AimTarget);
        Assert.Null(preview.TempBasalAdjustment);
        Assert.False(preview.BelowLowTarget);
    }

    [Fact]
    public void WithNoScheduledBasal_ThereIsAnEstimateAndNoTempBasal()
    {
        var preview = Preview(200, 1, Profile with { ScheduledBasal = 0 });

        Assert.Equal(0.6, preview.BolusEstimate, 9);
        Assert.Null(preview.TempBasalAdjustment);
    }

    [Theory]
    [InlineData(0, 100, 120)]
    [InlineData(50, 0, 120)]
    [InlineData(50, 100, 0)]
    public void AProfileThatLacksASensitivityOrATarget_GivesNoEstimate(double sensitivity, double low, double high)
    {
        var preview = Preview(200, 1, new BwpProfile(sensitivity, low, high, 1));

        Assert.Equal(["Missing sens, target_high, or target_low treatment profile fields"], preview.Errors!);
        Assert.Equal(0, preview.BolusEstimate);
    }

    [Theory]
    [InlineData(38, false)]
    [InlineData(39, true)]
    public void AReadingBelow39_IsAnErrorCodeAndNotAGlucose(int mgdl, bool usable) =>
        Assert.Equal(usable, Preview(mgdl, iob: 0).Errors is null);

    [Fact]
    public void TheRecentCarbs_AreTheNewestOfTheLastHour()
    {
        CarbIntake Carbs(double minutesAgo, double grams) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - (long)(minutesAgo * Minute)).UtcDateTime,
            Carbs = grams,
        };

        double? Recent(params CarbIntake[] carbs) => Preview(110, 0, carbs: carbs).RecentCarbs?.Carbs;

        Assert.Equal(20, Recent(Carbs(50, 10), Carbs(30, 20), Carbs(40, 30)));
        Assert.Equal(20, Recent(Carbs(30, 20), Carbs(-5, 40), Carbs(1, 0)));
        Assert.Null(Recent(Carbs(60, 10)));
    }

    [Fact]
    public void AnOutcomeEndingInAHalf_IsShownRoundedUp() =>
        Assert.Equal(101, Preview(mgdl: 113, iob: 0.25).OutcomeDisplay);

    private static BolusWizardResult Preview(int mgdl, double iob, BwpProfile? profile = null, params CarbIntake[] carbs) =>
        new BolusWizardService().Calculate(new BwpSandbox(
            Now, new Entry { Mgdl = mgdl, Mills = Now }, new IobResult { Iob = iob }, [.. carbs], profile ?? Profile));
}
