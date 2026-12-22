using System.Text.Json;
using FluentValidation.TestHelper;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// A V4 write that holds a start and an end, or a length, is refused when it ends before it starts.
/// </summary>
[Trait("Category", "Unit")]
public class EndNotBeforeStartRuleTests
{
    private static readonly DateOnly Day = new(2026, 3, 10);
    private static readonly DateTime Bedtime = new(2026, 3, 10, 22, 0, 0, DateTimeKind.Utc);

    public static TheoryData<DateOnly?, DateOnly?> PeriodsInOrder() => new()
    {
        { Day, Day.AddDays(1) },
        { Day, Day },
        { Day, null },
        { null, Day },
        { null, null },
    };

    [Fact]
    public void ADeviceThatEndsBeforeItStarts_IsRefused() =>
        new PatientDeviceValidator()
            .TestValidate(new PatientDevice { StartDate = Day, EndDate = Day.AddDays(-1) })
            .ShouldHaveValidationErrorFor(x => x.EndDate)
            .WithErrorMessage("EndDate must not be before StartDate");

    [Theory]
    [MemberData(nameof(PeriodsInOrder))]
    public void ADeviceWithItsDatesInOrder_Passes(DateOnly? start, DateOnly? end) =>
        new PatientDeviceValidator()
            .TestValidate(new PatientDevice { StartDate = start, EndDate = end })
            .ShouldNotHaveValidationErrorFor(x => x.EndDate);

    [Fact]
    public void AnInsulinThatEndsBeforeItStarts_IsRefused() =>
        new PatientInsulinValidator()
            .TestValidate(new PatientInsulin { StartDate = Day, EndDate = Day.AddDays(-1) })
            .ShouldHaveValidationErrorFor(x => x.EndDate)
            .WithErrorMessage("EndDate must not be before StartDate");

    [Theory]
    [MemberData(nameof(PeriodsInOrder))]
    public void AnInsulinWithItsDatesInOrder_Passes(DateOnly? start, DateOnly? end) =>
        new PatientInsulinValidator()
            .TestValidate(new PatientInsulin { StartDate = start, EndDate = end })
            .ShouldNotHaveValidationErrorFor(x => x.EndDate);

    [Fact]
    public void ASleepSessionThatEndsBeforeItStarts_IsRefused() =>
        new SleepSessionValidator()
            .TestValidate(new SleepSession { StartTime = Bedtime, EndTime = Bedtime.AddSeconds(-1) })
            .ShouldHaveValidationErrorFor(x => x.EndTime)
            .WithErrorMessage("EndTime must not be before StartTime");

    [Theory]
    [InlineData(0)]
    [InlineData(480)]
    public void ASleepSessionThatEndsAtOrAfterItsStart_Passes(int minutes) =>
        new SleepSessionValidator()
            .TestValidate(new SleepSession { StartTime = Bedtime, EndTime = Bedtime.AddMinutes(minutes) })
            .ShouldNotHaveValidationErrorFor(x => x.EndTime);

    /// <summary>The first pair is in order only as instants, the second only as text.</summary>
    [Theory]
    [InlineData("2026-03-10T01:00:00+02:00", "2026-03-09T23:30:00Z", true)]
    [InlineData("2026-03-09T23:30:00Z", "2026-03-10T01:00:00+02:00", false)]
    public void ASleepSession_IsComparedAsInstants(string start, string end, bool passes)
    {
        var session = JsonSerializer.Deserialize<SleepSession>(
            $$"""{"startTime":"{{start}}","endTime":"{{end}}"}""", JsonSerializerOptions.Web)!;

        var result = new SleepSessionValidator().TestValidate(session);

        if (passes)
            result.ShouldNotHaveValidationErrorFor(x => x.EndTime);
        else
            result.ShouldHaveValidationErrorFor(x => x.EndTime);
    }

    [Fact]
    public void ASleepSessionWithAnEndAndNoStart_IsRefusedForItsStartOnly() =>
        new SleepSessionValidator()
            .TestValidate(new SleepSession { EndTime = Bedtime })
            .ShouldHaveValidationErrorFor(x => x.StartTime)
            .WithErrorMessage(TimestampRule.Message)
            .Only();

    [Fact]
    public void ASleepStageThatEndsBeforeItStarts_IsRefusedByItsPlace() =>
        new SleepSessionValidator()
            .TestValidate(NightWith(Stage(0, 60), Stage(60, 59)))
            .ShouldHaveValidationErrorFor("Stages[1].EndTime")
            .WithErrorMessage("Stages[1].EndTime must not be before StartTime")
            .Only();

    [Fact]
    public void ASleepStageWithAnEndAndNoStart_IsRefused() =>
        new SleepSessionValidator()
            .TestValidate(NightWith(new SleepStageInterval { EndTime = Bedtime.AddHours(1) }))
            .ShouldHaveValidationErrorFor("Stages[0].StartTime")
            .WithErrorMessage(TimestampRule.Message)
            .Only();

    [Fact]
    public void ANullSleepStage_IsRefused() =>
        new SleepSessionValidator()
            .TestValidate(NightWith([null!]))
            .ShouldHaveValidationErrorFor("Stages[0]")
            .Only();

    [Fact]
    public void ASleepSampleWithNoTime_IsRefusedByItsPlace() =>
        new SleepSessionValidator()
            .TestValidate(NightWithSamples(new() { Timestamp = Bedtime, HeartRate = 52 }, new() { HeartRate = 53 }))
            .ShouldHaveValidationErrorFor("BiometricSamples[1].Timestamp")
            .WithErrorMessage(TimestampRule.Message)
            .Only();

    [Fact]
    public void ANullSleepSample_IsRefused() =>
        new SleepSessionValidator()
            .TestValidate(NightWithSamples([null!]))
            .ShouldHaveValidationErrorFor("BiometricSamples[0]")
            .Only();

    [Fact]
    public void ASleepSampleOutsideItsSession_Passes() =>
        new SleepSessionValidator()
            .TestValidate(NightWithSamples(new SleepBiometricSample { Timestamp = Bedtime.AddMinutes(-5) }))
            .ShouldNotHaveAnyValidationErrors();

    private static SleepSession NightWithSamples(params SleepBiometricSample[] samples) =>
        new() { StartTime = Bedtime, EndTime = Bedtime.AddHours(8), BiometricSamples = [.. samples] };

    /// <summary>In minutes from the start of an eight-hour session.</summary>
    [Theory]
    [InlineData(0, 60)]
    [InlineData(60, 60)]
    [InlineData(-10, 30)]
    [InlineData(470, 500)]
    [InlineData(500, 510)]
    public void ASleepStageOfNoLengthOrOutsideItsSession_Passes(int from, int to) =>
        new SleepSessionValidator()
            .TestValidate(NightWith(Stage(from, to)))
            .ShouldNotHaveAnyValidationErrors();

    private static SleepSession NightWith(params SleepStageInterval[] stages) =>
        new() { StartTime = Bedtime, EndTime = Bedtime.AddHours(8), Stages = [.. stages] };

    private static SleepStageInterval Stage(int from, int to) =>
        new() { StartTime = Bedtime.AddMinutes(from), EndTime = Bedtime.AddMinutes(to) };

    [Fact]
    public void AnActivityWithANegativeLength_IsRefused() =>
        new UpsertActivityRequestValidator()
            .TestValidate(new UpsertActivityRequest { Duration = -1 })
            .ShouldHaveValidationErrorFor(x => x.Duration)
            .WithErrorMessage("Duration must be >= 0");

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(30d)]
    public void AnActivityWithNoLengthZeroOrMore_Passes(double? duration) =>
        new UpsertActivityRequestValidator()
            .TestValidate(new UpsertActivityRequest { Duration = duration })
            .ShouldNotHaveValidationErrorFor(x => x.Duration);
}
