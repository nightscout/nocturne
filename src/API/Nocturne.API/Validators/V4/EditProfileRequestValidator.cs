using FluentValidation;
using Nocturne.API.Controllers.V4.Profiles;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="EditProfileRequest"/>: no null time block in a schedule.</summary>
public class EditProfileRequestValidator : AbstractValidator<EditProfileRequest>
{
    public EditProfileRequestValidator()
    {
        RuleForEach(x => x.Basal).NotNull();
        RuleForEach(x => x.CarbRatio).NotNull();
        RuleForEach(x => x.Sensitivity).NotNull();
        RuleForEach(x => x.TargetRange).NotNull();
    }
}
