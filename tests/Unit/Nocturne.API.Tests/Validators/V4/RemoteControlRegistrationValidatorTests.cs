using System.Text.Json;
using FluentAssertions;
using FluentValidation.TestHelper;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class RemoteControlRegistrationValidatorTests
{
    private readonly RemoteControlRegistrationValidator _validator = new();

    private static RemoteControlRegistration Valid() => new()
    {
        DeviceToken = "",
        BundleIdentifier = "",
        IsAPNSProduction = true,
        ScheduledSwitches = [Switch(weekday: 1, time: 0), Switch(weekday: 7, time: 86340)],
        ProfileEditLimits = new ProfileEditLimits { Units = "mmol/L" },
    };

    private static ScheduledProfileSwitch Switch(int weekday, int time) =>
        new() { Id = Guid.NewGuid().ToString(), Profile = "Weekend", Weekday = weekday, Time = time };

    [Fact]
    public void EmptyTokensAndTheEdgesOfTheWeekAndDay_Pass() =>
        _validator.TestValidate(Valid()).ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData(0, 0)]
    [InlineData(8, 0)]
    [InlineData(1, 30)]
    [InlineData(1, 86400)]
    [InlineData(1, -60)]
    public void ASwitchOffTheWeekOrOffAWholeMinuteOfTheDay_IsRefused(int weekday, int time)
    {
        var registration = Valid();
        registration.ScheduledSwitches = [Switch(weekday, time)];

        _validator.TestValidate(registration).IsValid.Should().BeFalse();
    }

    [Fact]
    public void MoreSwitchesThanTheCap_AreRefused()
    {
        var registration = Valid();
        registration.ScheduledSwitches =
            [.. Enumerable.Range(0, RemoteControlRegistrationValidator.MaxScheduledSwitches + 1).Select(i => Switch(i % 7 + 1, i * 60))];

        _validator.TestValidate(registration).ShouldHaveValidationErrorFor(x => x.ScheduledSwitches);
    }

    [Fact]
    public void MoreSwitchesThanTheFourteenTrioAndLoopAllowToday_Pass()
    {
        var registration = Valid();
        registration.ScheduledSwitches = [.. Enumerable.Range(0, 15).Select(i => Switch(i % 7 + 1, i * 60))];

        _validator.TestValidate(registration).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void AnUnnamedPreset_AsTrioSendsIt_Passes()
    {
        var registration = Valid();
        registration.OverridePresets = [new RemoteOverridePreset { Name = "" }];

        _validator.TestValidate(registration).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void ASwitchWithoutAProfile_IsRefused()
    {
        var registration = Valid();
        registration.ScheduledSwitches = [new ScheduledProfileSwitch { Id = "A1", Weekday = 1 }];

        _validator.TestValidate(registration).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("mg/dl")]
    [InlineData("mmol")]
    [InlineData("")]
    public void EditLimitsInAUnitFollowersDoNotRead_AreRefused(string units)
    {
        var registration = Valid();
        registration.ProfileEditLimits = new ProfileEditLimits { Units = units };

        _validator.TestValidate(registration).IsValid.Should().BeFalse();
    }

    [Fact]
    public void ProvenanceAndTokensPastTheirColumns_AreRefused()
    {
        var registration = Valid();
        registration.Device = new string('d', RecordColumnLengths.Provenance + 1);
        registration.App = new string('a', RecordColumnLengths.Provenance + 1);
        registration.DeviceToken = new string('t', ColumnLengths.RemoteControlRegistration.DeviceToken + 1);
        registration.TeamId = new string('t', ColumnLengths.RemoteControlRegistration.TeamId + 1);

        var result = _validator.TestValidate(registration);

        result.ShouldHaveValidationErrorFor(x => x.Device);
        result.ShouldHaveValidationErrorFor(x => x.App);
        result.ShouldHaveValidationErrorFor(x => x.DeviceToken);
        result.ShouldHaveValidationErrorFor(x => x.TeamId);
    }

    [Fact]
    public void AnEmptyRemoteCommand_IsRefused()
    {
        var registration = Valid();
        registration.RemoteCommands = ["bolus", ""];

        _validator.TestValidate(registration).IsValid.Should().BeFalse();
    }

    [Fact]
    public void TrioShapedEditLimits_Pass()
    {
        var registration = Valid();
        registration.ProfileEditLimits = new ProfileEditLimits
        {
            Units = "mg/dL", MaxBasal = 3, BasalRates = [0.05m, 0.1m], BasalMinimum = 0.05m,
            CarbRatio = new() { Min = 1, Max = 99, Step = 0.1m },
            Sensitivity = new() { Min = 9, Max = 540, Step = 1 },
            Target = new() { Min = 72, Max = 180, Step = 1 },
            MaxSegments = 48, SegmentSeconds = 1800,
        };

        _validator.TestValidate(registration).ShouldNotHaveAnyValidationErrors();
    }

    public static TheoryData<string, ProfileEditLimits> UnusableEditLimits => new()
    {
        { "a step of zero", new() { CarbRatio = new() { Min = 1, Max = 99, Step = 0 } } },
        { "a range upside down", new() { Target = new() { Min = 180, Max = 72, Step = 1 } } },
        { "no room for a segment", new() { MaxSegments = 0 } },
        { "a segment of no length", new() { SegmentSeconds = 0 } },
        { "a negative basal", new() { BasalRates = [-0.05m] } },
    };

    [Theory]
    [MemberData(nameof(UnusableEditLimits))]
    public void EditLimitsAnEditorCannotBeBuiltFrom_AreRefused(string because, ProfileEditLimits limits)
    {
        var registration = Valid();
        registration.ProfileEditLimits = limits;

        _validator.TestValidate(registration).IsValid.Should().BeFalse(because);
    }

    [Theory]
    [InlineData("store")]
    [InlineData("defaultProfile")]
    [InlineData("_id")]
    [InlineData("deviceToken")]
    public void AnExtraFieldUnderAKeyTheDocumentNames_IsRefused(string key)
    {
        var registration = Valid();
        registration.ExtraFields = new() { [key] = JsonSerializer.SerializeToElement("x") };

        _validator.TestValidate(registration).ShouldHaveValidationErrorFor(x => x.ExtraFields);
    }

    [Fact]
    public void AWatchTokenAsAnExtraField_Passes()
    {
        var registration = Valid();
        registration.ExtraFields = new() { ["watchDeviceToken"] = JsonSerializer.SerializeToElement("fake-watch-token") };

        _validator.TestValidate(registration).ShouldNotHaveAnyValidationErrors();
    }

    public static TheoryData<string, Action<RemoteControlRegistration>> OverCaps => new()
    {
        { "too many commands", r => r.RemoteCommands = [.. Enumerable.Repeat("bolus", RemoteControlRegistrationValidator.MaxRemoteCommands + 1)] },
        { "a command too long", r => r.RemoteCommands = [new string('c', RemoteControlRegistrationValidator.MaxNameLength + 1)] },
        { "too many presets", r => r.OverridePresets = [.. Enumerable.Range(0, RemoteControlRegistrationValidator.MaxOverridePresets + 1).Select(i => new RemoteOverridePreset { Name = $"p{i}" })] },
        { "a preset name too long", r => r.OverridePresets = [new RemoteOverridePreset { Name = new string('n', RemoteControlRegistrationValidator.MaxNameLength + 1) }] },
        { "too many fingerprints", r => r.ProfileFingerprints = Enumerable.Range(0, RemoteControlRegistrationValidator.MaxProfileFingerprints + 1).ToDictionary(i => $"p{i}", _ => "f") },
        { "too many basal rates", r => r.ProfileEditLimits = new() { BasalRates = [.. Enumerable.Repeat(0.1m, RemoteControlRegistrationValidator.MaxBasalRates + 1)] } },
        { "too many extra fields", r => r.ExtraFields = Enumerable.Range(0, RemoteControlRegistrationValidator.MaxExtraFields + 1).ToDictionary(i => $"f{i}", _ => JsonSerializer.SerializeToElement(1)) },
        { "an extra field too long", r => r.ExtraFields = new() { ["f"] = JsonSerializer.SerializeToElement(new string('x', RemoteControlRegistrationValidator.MaxExtraFieldLength)) } },
        { "a switch carrying too many extra fields", r => r.ScheduledSwitches = [new ScheduledProfileSwitch { Id = "A1", Profile = "Weekend", Weekday = 1, ExtensionData = Enumerable.Range(0, RemoteControlRegistrationValidator.MaxExtraFields + 1).ToDictionary(i => $"f{i}", _ => JsonSerializer.SerializeToElement(1)) }] },
    };

    [Theory]
    [MemberData(nameof(OverCaps))]
    public void ARegistrationPastACap_IsRefused(string because, Action<RemoteControlRegistration> overCap)
    {
        var registration = Valid();
        overCap(registration);

        _validator.TestValidate(registration).IsValid.Should().BeFalse(because);
    }
}
