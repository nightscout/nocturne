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
