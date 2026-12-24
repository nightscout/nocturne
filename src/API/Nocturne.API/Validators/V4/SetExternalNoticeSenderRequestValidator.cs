using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="SetExternalNoticeSenderRequest"/>: the sender id at the length of its column.</summary>
/// <seealso cref="NotificationsController"/>
public class SetExternalNoticeSenderRequestValidator : AbstractValidator<SetExternalNoticeSenderRequest>
{
    public SetExternalNoticeSenderRequestValidator()
    {
        RuleFor(x => x.SenderId).MaximumLength(ColumnLengths.ExternalNoticeMute.SenderId);
    }
}
