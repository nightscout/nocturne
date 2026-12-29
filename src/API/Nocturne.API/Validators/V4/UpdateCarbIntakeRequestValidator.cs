using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpdateCarbIntakeRequest"/> for the V4 carb intake update endpoint.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Timestamp must be a valid non-default <see cref="DateTimeOffset"/>.</description></item>
/// <item><description>The header rules of <see cref="RecordColumnRules"/>: caps on DataSource, Device and App.</description></item>
/// <item><description>Carbs must be non-negative.</description></item>
/// <item><description>AbsorptionTime, when provided, must be non-negative.</description></item>
/// <item><description>CorrelationId, when supplied, must be a non-empty GUID.</description></item>
/// </list>
/// </remarks>
/// <seealso cref="UpdateCarbIntakeRequest"/>
/// <seealso cref="Controllers.V4.Treatments.CarbIntakeController"/>
public class UpdateCarbIntakeRequestValidator : AbstractValidator<UpdateCarbIntakeRequest>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateCarbIntakeRequestValidator"/> class
    /// and configures all validation rules for carb intake updates.
    /// </summary>
    public UpdateCarbIntakeRequestValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.Carbs).GreaterThanOrEqualTo(0).WithMessage("Carbs must be >= 0");
        RuleFor(x => x.AbsorptionTime).GreaterThanOrEqualTo(0).When(x => x.AbsorptionTime is not null)
            .WithMessage("AbsorptionTime must be >= 0");
        RuleFor(x => x.CorrelationId)
            .Must(id => id != Guid.Empty)
            .When(x => x.CorrelationId.HasValue)
            .WithMessage("CorrelationId must be a non-empty GUID when supplied.");
        RuleFor(x => x.Carbs).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.FatGrams).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.ProteinGrams).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.CarbTime).WithinLimit(ValueLimits.Minutes);
        RuleFor(x => x.AbsorptionTime).WithinLimit(ValueLimits.AbsorptionMinutes);
    }
}
