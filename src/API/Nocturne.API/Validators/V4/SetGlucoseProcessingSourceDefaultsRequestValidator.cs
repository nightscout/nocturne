using FluentValidation;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="SetGlucoseProcessingSourceDefaultsRequest"/>: no null rule, and a prefix, a field
/// and a defined processing in each. An empty prefix would match every reading. Every upload is compared with the
/// whole list, so it holds at most <see cref="GlucoseProcessingSettings.MaxSourceDefaults"/> rules.
/// </summary>
public class SetGlucoseProcessingSourceDefaultsRequestValidator : AbstractValidator<SetGlucoseProcessingSourceDefaultsRequest>
{
    /// <summary>Longer than the name of any device or app a reading carries.</summary>
    private const int MaxTextLength = 256;

    public SetGlucoseProcessingSourceDefaultsRequestValidator()
    {
        RuleFor(x => x.Rules)
            .Must(rules => rules is not { Count: > GlucoseProcessingSettings.MaxSourceDefaults })
            .WithMessage($"At most {GlucoseProcessingSettings.MaxSourceDefaults} rules are allowed.");
        RuleForEach(x => x.Rules).NotNull().ChildRules(rule =>
        {
            rule.RuleFor(r => r.Match).NotEmpty().MaximumLength(MaxTextLength);
            rule.RuleFor(r => r.Field).NotEmpty().MaximumLength(MaxTextLength);
            rule.RuleFor(r => r.Processing).IsInEnum();
        });
    }
}
