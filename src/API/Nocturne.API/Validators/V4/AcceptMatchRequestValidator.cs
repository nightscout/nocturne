using FluentValidation;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="AcceptMatchRequest"/>: the food line it makes is within <see cref="ValueLimits"/>.</summary>
public class AcceptMatchRequestValidator : AbstractValidator<AcceptMatchRequest>
{
    public AcceptMatchRequestValidator()
    {
        RuleFor(x => x.Carbs).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.TimeOffsetMinutes).WithinLimit(ValueLimits.Minutes);
    }
}
