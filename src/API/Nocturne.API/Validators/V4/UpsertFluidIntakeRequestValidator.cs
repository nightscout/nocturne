using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertFluidIntakeRequest"/>: a timestamp, a volume from 0 to 100 L, the header
/// caps of <see cref="RecordColumnRules"/>, and Device and App at the length of their columns.
/// </summary>
/// <seealso cref="Controllers.V4.Health.FluidIntakeController"/>
public class UpsertFluidIntakeRequestValidator : AbstractValidator<UpsertFluidIntakeRequest>
{
    public UpsertFluidIntakeRequestValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.VolumeMl).InclusiveBetween(0m, 100_000m);
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).MaximumLength(RecordColumnLengths.HealthSampleLabel);
        RuleFor(x => x.App).MaximumLength(RecordColumnLengths.HealthSampleLabel);
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier).WithinProvenance();
        RuleFor(x => x.SyncIdentifier).WithinSyncIdentifier();
    }
}
