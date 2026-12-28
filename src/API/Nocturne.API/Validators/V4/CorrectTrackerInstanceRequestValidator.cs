using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="CorrectTrackerInstanceRequest"/>: each string at the length of the column it is stored in.
/// </summary>
/// <seealso cref="Controllers.V4.Monitoring.TrackersController"/>
public class CorrectTrackerInstanceRequestValidator : AbstractValidator<CorrectTrackerInstanceRequest>
{
    public CorrectTrackerInstanceRequestValidator()
    {
        RuleFor(x => x.StartNotes).MaximumLength(ColumnLengths.TrackerInstance.StartNotes);
        RuleFor(x => x.CompletionNotes).MaximumLength(ColumnLengths.TrackerInstance.CompletionNotes);
        RuleFor(x => x.CompletedAt).WithinCalendar();
    }
}
