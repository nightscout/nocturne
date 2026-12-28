using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertProfileActivationRequest"/>: the record header, a sync key it cannot be
/// stored without, and the ranges <see cref="CreateProfileActivationRequestValidator"/> allows a switch.
/// </summary>
/// <remarks>
/// The profile name is capped at the schedules' column, since a longer name can name no stored profile.
/// Only a requested switch may have a length: an effective one ends where its source's next starts,
/// as a connector's reading does.
/// </remarks>
public class UpsertProfileActivationRequestValidator : AbstractValidator<UpsertProfileActivationRequest>
{
    public UpsertProfileActivationRequestValidator()
    {
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier).WithinProvenance();
        RuleFor(x => x.SyncIdentifier).NotEmpty().WithinSyncIdentifier();
        RuleFor(x => x.Phase).IsInEnum();
        RuleFor(x => x.BaseProfileName).NotEmpty().MaximumLength(RecordColumnLengths.ScheduleProfileName);
        RuleFor(x => x.Percentage).InclusiveBetween(
            CreateProfileActivationRequest.MinPercentage, CreateProfileActivationRequest.MaxPercentage);
        RuleFor(x => x.TimeshiftHours).InclusiveBetween(
            -CreateProfileActivationRequest.MaxTimeshiftHours, CreateProfileActivationRequest.MaxTimeshiftHours);
        RuleFor(x => x.DurationMinutes)
            .InclusiveBetween(0, CreateProfileActivationRequest.MaxDurationMinutes)
            .When(x => x.DurationMinutes is not null);
        RuleFor(x => x.DurationMinutes)
            .Must(minutes => minutes is null or 0)
            .When(x => x.Phase == ProfileActivationPhase.Effective)
            .WithMessage("Only a requested switch may have a length.");
        RuleFor(x => x.EnteredBy).MaximumLength(ColumnLengths.ProfileActivation.EnteredBy);
        RuleFor(x => x.Notes).MaximumLength(2000).When(x => x.Notes is not null);
    }
}
