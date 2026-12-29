using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpdateStateSpanRequest"/> for the V4 state span endpoint, capping State
/// at the state span column it is stored in and refusing a time no date can hold.
/// </summary>
/// <seealso cref="StateSpansController"/>
public class UpdateStateSpanRequestValidator : AbstractValidator<UpdateStateSpanRequest>
{
    public UpdateStateSpanRequestValidator()
    {
        RuleFor(x => x.StartMills).WithinCalendar();
        RuleFor(x => x.EndMills).WithinCalendar();
        RuleFor(x => x.State).MaximumLength(ColumnLengths.StateSpan.State);
    }
}
