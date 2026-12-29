using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertBolusCalculationRequest"/> for the V4 bolus calculation upsert endpoint.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Timestamp must be a valid non-default <see cref="DateTimeOffset"/>.</description></item>
/// <item><description>The header caps of <see cref="RecordColumnRules"/>; BloodGlucoseInputSource at <see cref="ColumnLengths.BolusCalculation.BloodGlucoseInputSource"/>.</description></item>
/// <item><description>CarbInput and InsulinRecommendation, when provided, must be non-negative.</description></item>
/// <item><description>CarbRatio, when provided, must be strictly positive (division denominator).</description></item>
/// <item><description>CalculationType, when provided, must be a valid enum value.</description></item>
/// </list>
/// </remarks>
/// <seealso cref="UpsertBolusCalculationRequest"/>
/// <seealso cref="Controllers.V4.Treatments.BolusCalculationController"/>
public class UpsertBolusCalculationRequestValidator : AbstractValidator<UpsertBolusCalculationRequest>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UpsertBolusCalculationRequestValidator"/> class
    /// and configures all validation rules for bolus calculation upserts.
    /// </summary>
    public UpsertBolusCalculationRequestValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.CarbInput).GreaterThanOrEqualTo(0).When(x => x.CarbInput is not null)
            .WithMessage("CarbInput must be >= 0");
        RuleFor(x => x.CarbRatio).GreaterThan(0).When(x => x.CarbRatio is not null)
            .WithMessage("CarbRatio must be > 0");
        RuleFor(x => x.InsulinRecommendation).GreaterThanOrEqualTo(0).When(x => x.InsulinRecommendation is not null)
            .WithMessage("InsulinRecommendation must be >= 0");
        RuleFor(x => x.CalculationType).IsInEnum().When(x => x.CalculationType is not null);
        RuleFor(x => x.BloodGlucoseInputSource).MaximumLength(ColumnLengths.BolusCalculation.BloodGlucoseInputSource).When(x => x.BloodGlucoseInputSource is not null);
        RuleFor(x => x.BloodGlucoseInput).WithinLimit(ValueLimits.GlucoseMgdl);
        RuleFor(x => x.CarbInput).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.CarbRatio).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.InsulinOnBoard).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.InsulinRecommendation).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.InsulinRecommendationForCarbs).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.InsulinRecommendationForCorrection).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.InsulinProgrammed).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.EnteredInsulin).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.SplitNow).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.SplitExt).WithinLimit(ValueLimits.InsulinUnits);
        RuleFor(x => x.PreBolus).WithinLimit(ValueLimits.InsulinUnits);
    }
}
