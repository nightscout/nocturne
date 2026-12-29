using FluentValidation;
using FluentValidation.TestHelper;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class SnapshotRequestValidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);

    public static TheoryData<double, bool> Offsets => new()
    {
        { -365 * 24, true },
        { 14, true },
        { 24, true },
        { 24.01, false },
        { 73 * 365 * 24, false },
    };

    [Theory]
    [MemberData(nameof(Offsets))]
    public void A_snapshot_is_dated_no_further_ahead_than_a_wrong_clock_explains(double hours, bool accepted)
    {
        var at = Now.AddHours(hours);

        new UpsertApsSnapshotRequestValidator(_time).Validate(new UpsertApsSnapshotRequest { Timestamp = at })
            .IsValid.Should().Be(accepted);
        new UpsertPumpSnapshotRequestValidator(_time).Validate(new UpsertPumpSnapshotRequest { Timestamp = at })
            .IsValid.Should().Be(accepted);
        new UpsertUploaderSnapshotRequestValidator(_time).Validate(new UpsertUploaderSnapshotRequest { Timestamp = at })
            .IsValid.Should().Be(accepted);
    }

    /// <summary>The widest numbers loops and pumps report, with Loop's forecast below zero and its negative insulin on board.</summary>
    [Fact]
    public void What_loops_and_pumps_report_is_accepted()
    {
        new UpsertApsSnapshotRequestValidator(_time).TestValidate(new UpsertApsSnapshotRequest
        {
            Timestamp = Now, Iob = -4.2, BasalIob = -6, BolusIob = 60, Cob = 400, CurrentBg = 39, EventualBg = -320,
            TargetBg = 100, RecommendedBolus = 30, SensitivityRatio = 1.4, EnactedRate = 35, EnactedBolusVolume = 1,
        }).ShouldNotHaveAnyValidationErrors();
        new UpsertPumpSnapshotRequestValidator(_time).TestValidate(new UpsertPumpSnapshotRequest
        {
            Timestamp = Now, Reservoir = 300, BatteryVoltage = 1.5, Iob = -1, BolusIob = 20,
        }).ShouldNotHaveAnyValidationErrors();
        new UpsertUploaderSnapshotRequestValidator(_time).TestValidate(new UpsertUploaderSnapshotRequest
        {
            Timestamp = Now, BatteryVoltage = 4200, Temperature = -10,
        }).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(1e300)]
    [InlineData(-1e300)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void Every_number_has_a_limit(double value)
    {
        EveryNumberIsRefused(new UpsertApsSnapshotRequestValidator(_time), new UpsertApsSnapshotRequest { Timestamp = Now }, value);
        EveryNumberIsRefused(new UpsertPumpSnapshotRequestValidator(_time), new UpsertPumpSnapshotRequest { Timestamp = Now }, value);
        EveryNumberIsRefused(new UpsertUploaderSnapshotRequestValidator(_time), new UpsertUploaderSnapshotRequest { Timestamp = Now }, value);
    }

    private static void EveryNumberIsRefused<T>(IValidator<T> validator, T request, double value)
    {
        foreach (var number in typeof(T).GetProperties().Where(p => p.PropertyType == typeof(double?)))
        {
            number.SetValue(request, value);

            validator.Validate(request).Errors.Should().ContainSingle(number.Name)
                .Which.PropertyName.Should().Be(number.Name);
            number.SetValue(request, null);
        }
    }

    [Fact]
    public void The_answer_names_the_field_and_its_limit() =>
        new UpsertPumpSnapshotRequestValidator(_time)
            .Validate(new UpsertPumpSnapshotRequest { Timestamp = Now, Reservoir = 1e300 })
            .Errors.Single().ErrorMessage.Should().Be($"Reservoir must be a number of at most {ValueLimits.InsulinUnits}");
}
