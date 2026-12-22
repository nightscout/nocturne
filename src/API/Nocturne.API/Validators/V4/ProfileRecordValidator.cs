using FluentValidation;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// What every body of the V4 profile endpoints is validated for: a timestamp, the header caps of
/// <see cref="RecordColumnRules"/>, and ProfileName and LegacyId at their columns.
/// </summary>
/// <typeparam name="T">The therapy settings or schedule model the endpoint binds.</typeparam>
/// <seealso cref="Controllers.V4.Profiles.ProfileController"/>
public abstract class ProfileRecordValidator<T> : AbstractValidator<T>
    where T : V4RecordBase, IProfileScoped
{
    protected ProfileRecordValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.LegacyId).MaximumLength(RecordColumnLengths.LegacyId);
        RuleFor(x => x.ProfileName).MaximumLength(RecordColumnLengths.ScheduleProfileName);
    }
}

/// <summary>Validates the <see cref="BasalSchedule"/> body of the V4 profile endpoints.</summary>
public class BasalScheduleValidator : ProfileRecordValidator<BasalSchedule>
{
    public BasalScheduleValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates the <see cref="CarbRatioSchedule"/> body of the V4 profile endpoints.</summary>
public class CarbRatioScheduleValidator : ProfileRecordValidator<CarbRatioSchedule>
{
    public CarbRatioScheduleValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates the <see cref="SensitivitySchedule"/> body of the V4 profile endpoints.</summary>
public class SensitivityScheduleValidator : ProfileRecordValidator<SensitivitySchedule>
{
    public SensitivityScheduleValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates the <see cref="TargetRangeSchedule"/> body of the V4 profile endpoints.</summary>
public class TargetRangeScheduleValidator : ProfileRecordValidator<TargetRangeSchedule>
{
    public TargetRangeScheduleValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>
/// Validates the <see cref="TherapySettings"/> body of the V4 profile endpoints, and caps Timezone,
/// Units, EnteredBy and StartDate at their columns. It refuses a null Loop override preset.
/// </summary>
public class TherapySettingsValidator : ProfileRecordValidator<TherapySettings>
{
    public TherapySettingsValidator()
    {
        RuleFor(x => x.Timezone).MaximumLength(ColumnLengths.TherapySettings.Timezone);
        RuleFor(x => x.Units).MaximumLength(ColumnLengths.TherapySettings.Units);
        RuleFor(x => x.EnteredBy).MaximumLength(ColumnLengths.TherapySettings.EnteredBy);
        RuleFor(x => x.StartDate).MaximumLength(ColumnLengths.TherapySettings.StartDate);
        RuleForEach(x => x.LoopSettings!.OverridePresets).NotNull().When(x => x.LoopSettings is not null);
    }
}
