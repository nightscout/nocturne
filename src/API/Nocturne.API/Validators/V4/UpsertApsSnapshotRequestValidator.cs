using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertApsSnapshotRequest"/> for the V4 APS snapshot endpoint: a timestamp,
/// the header caps of <see cref="RecordColumnRules"/>, and AidVersion at its column length.
/// </summary>
/// <seealso cref="Controllers.V4.Devices.ApsSnapshotController"/>
public class UpsertApsSnapshotRequestValidator : AbstractValidator<UpsertApsSnapshotRequest>
{
    public UpsertApsSnapshotRequestValidator() : this(TimeProvider.System) { }

    public UpsertApsSnapshotRequestValidator(TimeProvider time)
    {
        RuleFor(x => x.Timestamp).TimestampRequired().NotFutureDated(time);
        RuleFor(x => x.PredictedStartTimestamp).WithinCalendar();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.SyncIdentifier).WithinSyncIdentifier();
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier);
        RuleFor(x => x.AidVersion).MaximumLength(ColumnLengths.ApsSnapshot.AidVersion);
        RuleFor(x => x.Iob).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.BasalIob).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.BolusIob).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.Cob).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.CurrentBg).WithinLimit(ValueLimits.GlucoseMgdl);
        RuleFor(x => x.EventualBg).WithinLimit(ValueLimits.GlucoseMgdl);
        RuleFor(x => x.TargetBg).WithinLimit(ValueLimits.GlucoseMgdl);
        RuleFor(x => x.RecommendedBolus).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.SensitivityRatio).WithinLimit(ValueLimits.SensitivityRatio);
        RuleFor(x => x.EnactedRate).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.EnactedBolusVolume).WithinLimit(ValueLimits.InsulinUnits);
    }
}
