using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Validators.V4;
using Nocturne.API.Services.SetupHub;

namespace Nocturne.API.Validators.Alerts;

/// <summary>Validates <see cref="SaveAlertSetupRequest"/>: no null rule or channel.</summary>
public class SaveAlertSetupRequestValidator : AbstractValidator<SaveAlertSetupRequest>
{
    public SaveAlertSetupRequestValidator()
    {
        RuleForEach(x => x.Rules).NotNull()
            .ChildRules(rule => rule.RuleFor(r => r.Threshold).WithinLimit(ValueLimits.GlucoseMgdl));
        RuleForEach(x => x.Channels).NotNull();
    }
}
