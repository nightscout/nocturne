using FluentValidation;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="EditProfileRequest"/>: no null time block in a schedule, and each value within <see cref="ValueLimits"/>.</summary>
public class EditProfileRequestValidator : AbstractValidator<EditProfileRequest>
{
    public EditProfileRequestValidator()
    {
        RuleForEach(x => x.Basal).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.InsulinUnits));
        RuleForEach(x => x.CarbRatio).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.Grams));
        RuleForEach(x => x.Sensitivity).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.GlucoseMgdl));
        RuleForEach(x => x.TargetRange).NotNull().ChildRules(e =>
        {
            e.RuleFor(x => x.Low).WithinLimit(ValueLimits.GlucoseMgdl);
            e.RuleFor(x => x.High).WithinLimit(ValueLimits.GlucoseMgdl);
        });
        RuleFor(x => x.Dia).WithinLimit(ValueLimits.InsulinActionHours);
    }
}
