using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;

namespace Nocturne.API.Validators.Admin;

/// <summary>Validates <see cref="AddMemberRequest"/>: no null direct permission.</summary>
public class AddMemberRequestValidator : AbstractValidator<AddMemberRequest>
{
    public AddMemberRequestValidator()
    {
        RuleForEach(x => x.DirectPermissions).NotNull();
    }
}
