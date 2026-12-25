using FluentValidation;
using Nocturne.API.Controllers.V4.Profiles;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="SetGlucoseProcessingSourceDefaultsRequest"/>: no null rule, and a prefix, a field
/// and a defined processing in each. An empty prefix would match every reading.
/// </summary>
public class SetGlucoseProcessingSourceDefaultsRequestValidator : AbstractValidator<SetGlucoseProcessingSourceDefaultsRequest>
{
    public SetGlucoseProcessingSourceDefaultsRequestValidator()
    {
        RuleForEach(x => x.Rules).NotNull().ChildRules(rule =>
        {
            rule.RuleFor(r => r.Match).NotEmpty();
            rule.RuleFor(r => r.Field).NotEmpty();
            rule.RuleFor(r => r.Processing).IsInEnum();
        });
    }
}
