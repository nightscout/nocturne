using FluentValidation;
using Nocturne.API.Services.SetupHub;

namespace Nocturne.API.Validators.Alerts;

/// <summary>Validates <see cref="SaveAlertSetupRequest"/>: no null rule or channel.</summary>
public class SaveAlertSetupRequestValidator : AbstractValidator<SaveAlertSetupRequest>
{
    public SaveAlertSetupRequestValidator()
    {
        RuleForEach(x => x.Rules).NotNull();
        RuleForEach(x => x.Channels).NotNull();
    }
}
