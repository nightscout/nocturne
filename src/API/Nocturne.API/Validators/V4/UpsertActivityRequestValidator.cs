using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertActivityRequest"/> for the V4 activity endpoint. Type is capped at the state
/// span column it goes to. EnteredBy goes to a span's or a sleep session's metadata, which has no limit, and
/// is capped at the <c>entered_by</c> column of the heart rates and step counts an activity can also become.
/// </summary>
/// <seealso cref="Controllers.V4.Health.ActivityController"/>
public class UpsertActivityRequestValidator : AbstractValidator<UpsertActivityRequest>
{
    public UpsertActivityRequestValidator()
    {
        RuleFor(x => x.Type).MaximumLength(ColumnLengths.StateSpan.State);
        RuleFor(x => x.EnteredBy).MaximumLength(RecordColumnLengths.HealthSampleLabel);
        RuleFor(x => x.Duration).GreaterThanOrEqualTo(0).When(x => x.Duration is not null)
            .WithMessage("Duration must be >= 0");
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Duration).WithinLimit(ValueLimits.Minutes);
        RuleFor(x => x.Mills).WithinCalendar();
        RuleFor(x => x.Distance).WithinLimit(ValueLimits.Unscaled);
        RuleFor(x => x.Energy).WithinLimit(ValueLimits.Unscaled);
    }
}
