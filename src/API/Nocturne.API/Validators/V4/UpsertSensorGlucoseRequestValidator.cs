using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertSensorGlucoseRequest"/> for the V4 sensor glucose (CGM) upsert endpoint.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Timestamp must be a valid non-default <see cref="DateTimeOffset"/>.</description></item>
/// <item><description>The header rules of <see cref="RecordColumnRules"/>: caps on DataSource, SyncIdentifier, Device and App, and DataSource required when SyncIdentifier is supplied.</description></item>
/// <item><description>Mgdl must be between 0 and 10,000 (mg/dL range guard), and is required unless SmoothedMgdl or UnsmoothedMgdl is sent.</description></item>
/// <item><description>Direction, when provided, must be a valid <see cref="Core.Models.V4.GlucoseDirection"/> enum value.</description></item>
/// <item><description>Quality, when provided, must be a valid <see cref="Core.Models.V4.SensorGlucoseQuality"/>; SensorStatus is capped at its column's width.</description></item>
/// <item><description>OutsideSensorRange, when provided, must be a valid <see cref="Core.Models.V4.SensorRangeSide"/>.</description></item>
/// </list>
/// </remarks>
/// <seealso cref="UpsertSensorGlucoseRequest"/>
/// <seealso cref="Controllers.V4.Glucose.SensorGlucoseController"/>
public class UpsertSensorGlucoseRequestValidator : AbstractValidator<UpsertSensorGlucoseRequest>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UpsertSensorGlucoseRequestValidator"/> class
    /// and configures all validation rules for sensor glucose upserts.
    /// </summary>
    public UpsertSensorGlucoseRequestValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.SyncIdentifier).WithinSyncIdentifier();
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier);
        RuleFor(x => x.Mgdl).NotNull()
            .When(x => x.SmoothedMgdl is null && x.UnsmoothedMgdl is null)
            .WithMessage("Mgdl is required unless SmoothedMgdl or UnsmoothedMgdl is sent");
        RuleFor(x => x.Mgdl).InclusiveBetween(0, 10000).WithMessage("Mgdl must be between 0 and 10000");
        RuleFor(x => x.Direction).IsInEnum().When(x => x.Direction is not null);
        RuleFor(x => x.Quality).IsInEnum().When(x => x.Quality is not null);
        RuleFor(x => x.OutsideSensorRange).IsInEnum().When(x => x.OutsideSensorRange is not null);
        RuleFor(x => x.SensorStatus).MaximumLength(ColumnLengths.SensorGlucose.SensorStatus).When(x => x.SensorStatus is not null);
        RuleFor(x => x.GlucoseProcessing)
            .Must(v => Core.Models.EnumNames.TryParseDefined<Core.Models.V4.GlucoseProcessing>(v, out _))
            .When(x => x.GlucoseProcessing is not null)
            .WithMessage("GlucoseProcessing must be 'Smoothed' or 'Unsmoothed'");
        RuleFor(x => x.SmoothedMgdl)
            .InclusiveBetween(0, 10000)
            .When(x => x.SmoothedMgdl is not null);
        RuleFor(x => x.UnsmoothedMgdl)
            .InclusiveBetween(0, 10000)
            .When(x => x.UnsmoothedMgdl is not null);
        RuleFor(x => x.TrendRate).WithinLimit(ValueLimits.GlucoseMgdlPerMinute);
        RuleFor(x => x.Delta).WithinLimit(ValueLimits.GlucoseMgdl);
        RuleFor(x => x.Filtered).WithinLimit(ValueLimits.Unscaled);
        RuleFor(x => x.Unfiltered).WithinLimit(ValueLimits.Unscaled);
    }
}
