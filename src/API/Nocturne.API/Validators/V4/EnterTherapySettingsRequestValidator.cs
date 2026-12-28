using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Controllers.V4.Identity;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="EnterTherapySettingsRequest"/>: no null time block in a schedule.</summary>
public class EnterTherapySettingsRequestValidator : AbstractValidator<EnterTherapySettingsRequest>
{
    public EnterTherapySettingsRequestValidator()
    {
        RuleForEach(x => x.Basal).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.InsulinUnits));
        RuleForEach(x => x.CarbRatio).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.Grams));
        RuleForEach(x => x.Sensitivity).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.GlucoseMgdl));
        RuleForEach(x => x.TargetRange).NotNull().ChildRules(e =>
        {
            e.RuleFor(x => x.Low).WithinLimit(ValueLimits.GlucoseMgdl);
            e.RuleFor(x => x.High).WithinLimit(ValueLimits.GlucoseMgdl);
        });
        RuleFor(x => x.CarbsHr).WithinLimit(ValueLimits.Grams);
    }
}
