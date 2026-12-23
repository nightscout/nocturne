using FluentValidation;
using Nocturne.API.Controllers.V4.Identity;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="EnterTherapySettingsRequest"/>: no null time block in a schedule.</summary>
public class EnterTherapySettingsRequestValidator : AbstractValidator<EnterTherapySettingsRequest>
{
    public EnterTherapySettingsRequestValidator()
    {
        RuleForEach(x => x.Basal).NotNull();
        RuleForEach(x => x.CarbRatio).NotNull();
        RuleForEach(x => x.Sensitivity).NotNull();
        RuleForEach(x => x.TargetRange).NotNull();
    }
}
