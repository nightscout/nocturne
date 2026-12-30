using FluentValidation;
using Nocturne.API.Models;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates a <see cref="WidgetPushTokenRequest"/>. No message repeats a value, since one is the token.</summary>
public class WidgetPushTokenRequestValidator : AbstractValidator<WidgetPushTokenRequest>
{
    public static readonly IReadOnlySet<string> Environments = new HashSet<string>(StringComparer.Ordinal) { "sandbox", "production" };

    public WidgetPushTokenRequestValidator()
    {
        RuleFor(x => x.InstallId)
            .NotEmpty()
            .MaximumLength(ColumnLengths.WidgetPushToken.InstallId)
            .Must(id => id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            .WithMessage("The install id may hold only letters, digits, dots, hyphens and underscores.")
            .When(x => x.InstallId is not null, ApplyConditionTo.CurrentValidator);
        RuleFor(x => x.Token)
            .NotEmpty()
            .MaximumLength(ColumnLengths.WidgetPushToken.Token)
            .Must(token => token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit))
            .WithMessage("The token must be hex, two characters for each byte.")
            .When(x => x.Token is not null, ApplyConditionTo.CurrentValidator);
        RuleFor(x => x.Environment)
            .Must(environment => environment is not null && Environments.Contains(environment))
            .WithMessage("The environment must be sandbox or production.");
        RuleFor(x => x.AppId).NotEmpty().MaximumLength(ColumnLengths.WidgetPushToken.AppId);
    }
}
