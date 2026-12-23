using FluentValidation;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.Alerts;

/// <summary>
/// Validates <see cref="AcknowledgeRequest"/>: the acknowledger at the length of the excursion column it is stored
/// in when the caller carries no name of its own, and the app at the length of its column.
/// </summary>
public class AcknowledgeRequestValidator : AbstractValidator<AcknowledgeRequest>
{
    public AcknowledgeRequestValidator()
    {
        RuleFor(x => x.AcknowledgedBy).MaximumLength(ColumnLengths.AlertExcursion.AcknowledgedBy);
        RuleFor(x => x.App).MaximumLength(ColumnLengths.AlertExcursion.AcknowledgedApp);
    }
}
