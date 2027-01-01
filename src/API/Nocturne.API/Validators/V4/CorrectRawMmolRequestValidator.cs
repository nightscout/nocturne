using FluentValidation;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="CorrectRawMmolRequest"/>: no null time block, and each value within <see cref="ValueLimits"/>.</summary>
public class CorrectRawMmolRequestValidator : AbstractValidator<CorrectRawMmolRequest>
{
    public CorrectRawMmolRequestValidator()
    {
        RuleForEach(x => x.Sensitivity).NotNull().ChildRules(e => e.RuleFor(x => x.Value).WithinLimit(ValueLimits.GlucoseMgdl));
        RuleForEach(x => x.TargetRange).NotNull().ChildRules(e =>
        {
            e.RuleFor(x => x.Low).WithinLimit(ValueLimits.GlucoseMgdl);
            e.RuleFor(x => x.High).WithinLimit(ValueLimits.GlucoseMgdl);
        });
    }
}
