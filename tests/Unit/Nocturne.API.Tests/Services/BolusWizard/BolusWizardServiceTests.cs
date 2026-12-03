using Moq;
using Nocturne.API.Services.BolusWizard;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.BolusWizard;

/// <summary>
/// Unit tests for BolusWizardService with exact 1:1 legacy JavaScript compatibility
/// Based on ClientApp/mocha-tests/boluswizardpreview.test.js test cases
/// Implements Arrange-Act-Assert pattern with proper line spacing
/// </summary>
[Parity("boluswizardpreview.test.js")]
public class BolusWizardServiceTests
{
    private readonly BolusWizardService _service;

    public BolusWizardServiceTests()
    {
        _service = new BolusWizardService();
    }

    [Fact]
    public void Calculate_WithZeroIOB_ShouldReturnZeroBolusEstimate()
    {
        // Arrange
        var mockSandbox = CreateMockSandbox(
            currentBG: 100,
            iob: 0,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 90,
                TargetHigh = 120,
                TargetLow = 100,
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(0, result.Effect);
        Assert.Equal(0, result.EffectDisplay);
        Assert.Equal(100, result.Outcome);
        Assert.Equal(100, result.OutcomeDisplay);
        Assert.Equal(0, result.BolusEstimate);
        Assert.Equal("BWP: 0U", result.DisplayLine);
    }

    [Fact]
    public void Calculate_WithOneUnitIOB_ShouldCalculateCorrectly()
    {
        // Arrange
        var mockSandbox = CreateMockSandbox(
            currentBG: 100,
            iob: 1.0,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 50,
                TargetHigh = 100,
                TargetLow = 50,
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(50, Math.Round(result.Effect));
        Assert.Equal(50, result.EffectDisplay);
        Assert.Equal(50, Math.Round(result.Outcome));
        Assert.Equal(50, result.OutcomeDisplay);
        Assert.Equal(0, result.BolusEstimate);
        Assert.Equal("BWP: 0U", result.DisplayLine);
    }

    [Fact]
    public void Calculate_WithIOBResultingInGoingLow_ShouldRecommendNegativeBolus()
    {
        // Arrange
        var mockSandbox = CreateMockSandbox(
            currentBG: 100,
            iob: 1.0,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 50,
                TargetHigh = 200,
                TargetLow = 100,
                Basal = 1.0,
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(50, Math.Round(result.Effect));
        Assert.Equal(50, result.EffectDisplay);
        Assert.Equal(50, Math.Round(result.Outcome));
        Assert.Equal(50, result.OutcomeDisplay);
        Assert.Equal(-1, Math.Round(result.BolusEstimate));
        Assert.Equal("BWP: -1.00U", result.DisplayLine);
        Assert.NotNull(result.TempBasalAdjustment);
        Assert.Equal(-100, result.TempBasalAdjustment.ThirtyMin);
        Assert.Equal(0, result.TempBasalAdjustment.OneHour);
    }

    [Fact]
    public void Calculate_WithIOBInMMOL_ShouldCalculateCorrectly()
    {
        // Arrange
        // MMOL conversion: 100 mg/dL = 5.6 mmol/L
        var mockSandbox = CreateMockSandbox(
            currentBG: 5.6, // 100 mg/dL in mmol/L
            iob: 1.0,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 10, // mmol/L per unit
                TargetHigh = 10,
                TargetLow = 5.6,
                Basal = 1.0,
                Units = "mmol",
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(10, result.Effect);
        Assert.Equal(-4.4, result.Outcome);
        Assert.Equal(-1, result.BolusEstimate);
        Assert.Equal("BWP: -1.00U", result.DisplayLine);
        Assert.NotNull(result.TempBasalAdjustment);
        Assert.Equal(-100, result.TempBasalAdjustment.ThirtyMin);
        Assert.Equal(0, result.TempBasalAdjustment.OneHour);
    }

    [Fact]
    public void Calculate_WithPartialIOBInMMOL_ShouldCalculateCorrectly()
    {
        // Arrange
        // 175 mg/dL = 9.7 mmol/L, 153 mg/dL = 8.5 mmol/L
        var mockSandbox = CreateMockSandbox(
            currentBG: 8.5, // 153 mg/dL in mmol/L
            iob: 0.45,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 9, // mmol/L per unit
                TargetHigh = 6,
                TargetLow = 5,
                Basal = 0.125,
                Units = "mmol",
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(4.05, result.Effect);
        Assert.Equal(4.45, result.Outcome);
        Assert.Equal(-6, Math.Round(result.BolusEstimate * 100));
        Assert.Equal("BWP: -0.07U", result.DisplayLine);
        Assert.NotNull(result.TempBasalAdjustment);
        Assert.Equal(2, result.TempBasalAdjustment.ThirtyMin);
        Assert.Equal(51, result.TempBasalAdjustment.OneHour);
    }

    [Fact]
    public void Calculate_WithHighBG_ShouldRecommendPositiveBolus()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var mockSandbox = CreateMockSandbox(
            currentBG: 180,
            iob: 0,
            carbIntakes: new List<CarbIntake>(),
            profileData: new TestProfileData
            {
                Sens = 50,
                TargetHigh = 120,
                TargetLow = 100,
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.Equal(0, result.Effect);
        Assert.Equal(180, result.Outcome);
        Assert.Equal(1.2, result.BolusEstimate); // (180 - 120) / 50
        Assert.Equal(120, result.AimTarget);
        Assert.Equal("above high", result.AimTargetString);
    }

    [Fact]
    public void Calculate_WithRecentCarbs_ShouldFindRecentCarbs()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recentTime = now - 30 * 60 * 1000; // 30 minutes ago
        var recentTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(recentTime).UtcDateTime;
        var carbIntakes = new List<CarbIntake>
        {
            new CarbIntake { Timestamp = recentTimestamp, Carbs = 45 },
        };

        var mockSandbox = CreateMockSandbox(
            currentBG: 150,
            iob: 0,
            carbIntakes: carbIntakes,
            profileData: new TestProfileData
            {
                Sens = 50,
                TargetHigh = 120,
                TargetLow = 100,
            }
        );

        // Act
        var result = _service.Calculate(mockSandbox.Object);

        // Assert
        Assert.NotNull(result.RecentCarbs);
        Assert.Equal(45, result.RecentCarbs.Carbs);
        Assert.Equal(recentTime, result.RecentCarbs.Mills);
    }

    [Fact]
    public void CheckMissingInfo_WithMissingProfile_ShouldReturnError()
    {
        // Arrange
        var mockSandbox = new Mock<IBwpSandbox>();
        mockSandbox.Setup(s => s.GetProfile()).Returns((IBwpProfile?)null);
        mockSandbox.Setup(s => s.Iob).Returns((Nocturne.Core.Models.IobResult?)null);
        mockSandbox.Setup(s => s.LastSGVEntry()).Returns((Entry?)null);

        // Act
        var errors = _service.CheckMissingInfo(mockSandbox.Object);

        // Assert
        Assert.Contains("Missing need a treatment profile", errors);
        Assert.True(errors.Count >= 1); // May have additional errors which is expected
    }

    [Fact]
    public void CheckMissingInfo_WithMissingIOB_ShouldReturnError()
    {
        // Arrange
        var mockProfile = new Mock<IBwpProfile>();
        mockProfile.Setup(p => p.HasData()).Returns(true);
        mockProfile.Setup(p => p.GetSensitivity(It.IsAny<long>(), null)).Returns(50);
        mockProfile.Setup(p => p.GetHighBGTarget(It.IsAny<long>(), null)).Returns(120);
        mockProfile.Setup(p => p.GetLowBGTarget(It.IsAny<long>(), null)).Returns(100);

        // Create concrete Entry object
        var entry = new Entry
        {
            Mgdl = 100,
            Mills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var mockSandbox = new Mock<IBwpSandbox>();
        mockSandbox.Setup(s => s.GetProfile()).Returns(mockProfile.Object);
        mockSandbox.Setup(s => s.Iob).Returns((Nocturne.Core.Models.IobResult?)null);
        mockSandbox.Setup(s => s.LastSGVEntry()).Returns(entry);
        mockSandbox.Setup(s => s.IsCurrent(It.IsAny<Entry>())).Returns(true);

        // Act
        var errors = _service.CheckMissingInfo(mockSandbox.Object);

        // Assert
        Assert.Contains("Missing IOB property", errors);
    }

    [Fact]
    public void Calculate_WithAnUnknownIob_ReportsTheMissingIobAndSuggestsNoBolus()
    {
        var sandbox = CreateMockSandbox(currentBG: 200, iob: 0);
        sandbox.Setup(s => s.Iob).Returns(new Nocturne.Core.Models.IobResult { Source = "Care Portal" });

        var result = _service.Calculate(sandbox.Object);

        Assert.Contains("Missing IOB property", result.Errors);
        Assert.Equal(0, result.BolusEstimate);
    }

    [Fact]
    public void HighSnoozedByIOB_WithHighBGAndLowBolusEstimate_ShouldReturnTrue()
    {
        // Arrange
        var result = new BolusWizardResult { ScaledSGV = 200, BolusEstimate = 0.05 };
        var settings = new BwpNotificationSettings { SnoozeBWP = 0.10 };
        var mockSandbox = new Mock<IBwpSandbox>();

        // Act
        var shouldSnooze = _service.HighSnoozedByIOB(result, settings, mockSandbox.Object);

        // Assert
        Assert.True(shouldSnooze);
    }

    [Fact]
    public void HighSnoozedByIOB_WithHighBGAndHighBolusEstimate_ShouldReturnFalse()
    {
        // Arrange
        var result = new BolusWizardResult { ScaledSGV = 200, BolusEstimate = 0.15 };
        var settings = new BwpNotificationSettings { SnoozeBWP = 0.10 };
        var mockSandbox = new Mock<IBwpSandbox>();

        // Act
        var shouldSnooze = _service.HighSnoozedByIOB(result, settings, mockSandbox.Object);

        // Assert
        Assert.False(shouldSnooze);
    }

    private Mock<IBwpSandbox> CreateMockSandbox(
        double currentBG,
        double iob,
        List<CarbIntake>? carbIntakes = null,
        TestProfileData? profileData = null
    )
    {
        profileData ??= new TestProfileData();
        carbIntakes ??= new List<CarbIntake>();

        var mockProfile = new Mock<IBwpProfile>();
        mockProfile.Setup(p => p.HasData()).Returns(true);
        mockProfile.Setup(p => p.GetSensitivity(It.IsAny<long>(), null)).Returns(profileData.Sens);
        mockProfile
            .Setup(p => p.GetHighBGTarget(It.IsAny<long>(), null))
            .Returns(profileData.TargetHigh);
        mockProfile
            .Setup(p => p.GetLowBGTarget(It.IsAny<long>(), null))
            .Returns(profileData.TargetLow);
        mockProfile.Setup(p => p.GetTotalBasal(It.IsAny<long>(), null)).Returns(profileData.Basal);

        // Create concrete Entry object instead of mocking
        var entry = new Entry
        {
            Mgdl = (int)
                Math.Round(
                    currentBG * (profileData.Units == "mmol" ? GlucoseConstants.MgdlPerMmol : 1)
                ),
            Mills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        // Create concrete IobResult object instead of mocking
        var iobResult = new Nocturne.Core.Models.IobResult
        {
            Iob = iob,
            Activity = 0.0, // Default activity
            Mills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var mockSandbox = new Mock<IBwpSandbox>();
        mockSandbox.Setup(s => s.GetProfile()).Returns(mockProfile.Object);
        mockSandbox.Setup(s => s.LastSGVEntry()).Returns(entry);
        mockSandbox.Setup(s => s.LastScaledSGV()).Returns(currentBG);
        mockSandbox.Setup(s => s.IsCurrent(It.IsAny<Entry>())).Returns(true);
        mockSandbox.Setup(s => s.GetCarbIntakes()).Returns(carbIntakes);
        mockSandbox.Setup(s => s.Iob).Returns(iobResult);
        mockSandbox.Setup(s => s.Time).Returns(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var mgdlSandbox = new BwpSandbox(0, null, null, [], null);
        mockSandbox
            .Setup(s => s.RoundInsulinForDisplayFormat(It.IsAny<double>()))
            .Returns<double>(mgdlSandbox.RoundInsulinForDisplayFormat);
        mockSandbox
            .Setup(s => s.RoundBGToDisplayFormat(It.IsAny<double>()))
            .Returns<double>(bg => profileData.Units == "mmol" ? Math.Floor(bg * 10 + 0.5) / 10 : mgdlSandbox.RoundBGToDisplayFormat(bg));

        return mockSandbox;
    }

    private class TestProfileData
    {
        public double Sens { get; set; }
        public double TargetHigh { get; set; }
        public double TargetLow { get; set; }
        public double Basal { get; set; }
        public string? Units { get; set; }
    }
}
