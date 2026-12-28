using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="CreateTrackerDefinitionRequest"/>: each string at the length of the column it is stored in,
/// and each notification threshold through <see cref="CreateNotificationThresholdRequestValidator"/>.
/// </summary>
/// <seealso cref="Controllers.V4.Monitoring.TrackersController"/>
public class CreateTrackerDefinitionRequestValidator : AbstractValidator<CreateTrackerDefinitionRequest>
{
    public CreateTrackerDefinitionRequestValidator()
    {
        RuleFor(x => x.Name).MaximumLength(ColumnLengths.TrackerDefinition.Name);
        RuleFor(x => x.Description).MaximumLength(ColumnLengths.TrackerDefinition.Description);
        RuleFor(x => x.Icon).MaximumLength(ColumnLengths.TrackerDefinition.Icon);
        RuleFor(x => x.TriggerNotesContains).MaximumLength(ColumnLengths.TrackerDefinition.TriggerNotesContains);
        RuleFor(x => x.StartEventType).MaximumLength(ColumnLengths.TrackerDefinition.StartEventType);
        RuleFor(x => x.CompletionEventType).MaximumLength(ColumnLengths.TrackerDefinition.CompletionEventType);
        RuleFor(x => x.NotificationThresholds)
            .Must(thresholds => thresholds is null || thresholds.Count <= CreateNotificationThresholdRequestValidator.MaxPerTracker)
            .WithMessage($"A tracker can have at most {CreateNotificationThresholdRequestValidator.MaxPerTracker} notifications.");
        RuleForEach(x => x.NotificationThresholds).NotNull().SetValidator(new CreateNotificationThresholdRequestValidator());
    }
}
