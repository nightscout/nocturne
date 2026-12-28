using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="CarbIntakeFoodRequest"/>: its chosen id, and the note at the length of its column.
/// </summary>
/// <seealso cref="Controllers.V4.Treatments.NutritionController"/>
public class CarbIntakeFoodRequestValidator : AbstractValidator<CarbIntakeFoodRequest>
{
    public CarbIntakeFoodRequestValidator()
    {
        RuleFor(x => x.RecordId).ChosenRecordId();
        RuleFor(x => x.Note).MaximumLength(ColumnLengths.TreatmentFood.Note);
        RuleFor(x => x.Portions).WithinLimit(ValueLimits.Unscaled);
        RuleFor(x => x.Carbs).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.TimeOffsetMinutes).WithinLimit(ValueLimits.Minutes);
    }
}
