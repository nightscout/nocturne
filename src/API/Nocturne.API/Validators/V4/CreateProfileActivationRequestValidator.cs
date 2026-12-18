using FluentValidation;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="CreateProfileActivationRequest"/> against the ranges AAPS's profile switch
/// dialog allows (<c>Constants.CPP_MIN_PERCENTAGE</c>..<c>CPP_MAX_PERCENTAGE</c>,
/// <c>CPP_MIN_TIMESHIFT</c>..<c>CPP_MAX_TIMESHIFT</c>, <c>MAX_PROFILE_SWITCH_DURATION</c>), so a switch
/// recorded here could also be one AAPS runs.
/// </summary>
public class CreateProfileActivationRequestValidator : AbstractValidator<CreateProfileActivationRequest>
{
    public CreateProfileActivationRequestValidator()
    {
        RuleFor(x => x.BaseProfileName).NotEmpty().MaximumLength(RecordColumnLengths.ProfileName);
        RuleFor(x => x.Percentage).InclusiveBetween(CreateProfileActivationRequest.MinPercentage, CreateProfileActivationRequest.MaxPercentage);
        RuleFor(x => x.TimeshiftHours).InclusiveBetween(-CreateProfileActivationRequest.MaxTimeshiftHours, CreateProfileActivationRequest.MaxTimeshiftHours);
        RuleFor(x => x.DurationMinutes).InclusiveBetween(0, CreateProfileActivationRequest.MaxDurationMinutes).When(x => x.DurationMinutes is not null);
        RuleFor(x => x.Notes).MaximumLength(2000).When(x => x.Notes is not null);
    }
}
