using FluentValidation;
using Nocturne.API.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.AppPush;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates a <see cref="AppPushTokenRequest"/>. No message repeats a value, since one is the token.</summary>
public class AppPushTokenRequestValidator : AbstractValidator<AppPushTokenRequest>
{
    public static readonly IReadOnlySet<string> Environments = new HashSet<string>(StringComparer.Ordinal) { "sandbox", "production" };

    public AppPushTokenRequestValidator()
    {
        RuleFor(x => x.Kind)
            .MaximumLength(ColumnLengths.AppPushToken.Kind)
            .Must(kind => kind == AppPushTokenKinds.Widget || IsLiveActivity(kind))
            .WithMessage($"The kind must be {AppPushTokenKinds.Widget}, {string.Join(" or ", AppPushTokenKinds.LiveActivity)}.");
        RuleFor(x => x.LiveActivityTurnedOn)
            .Equal(true)
            .When(x => IsLiveActivity(x.Kind))
            .WithMessage("Turn the Live Activity on first. The server keeps no token of it before.");
        RuleFor(x => x.ActivityStartedMills)
            .InclusiveBetween(0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            .WithMessage("The start must be in Unix milliseconds.");
        RuleFor(x => x.ActivityStartedMills)
            .NotNull()
            .When(x => x.Kind == AppPushTokenKinds.LiveActivityUpdate)
            .WithMessage("The start of the activity is missing.");
        RuleFor(x => x.ActivityStartedMills)
            .Null()
            .When(x => x.Kind != AppPushTokenKinds.LiveActivityUpdate)
            .WithMessage($"Only the kind {AppPushTokenKinds.LiveActivityUpdate} has the start of an activity.");
        RuleFor(x => x.InstallId)
            .NotEmpty()
            .MaximumLength(ColumnLengths.AppPushToken.InstallId)
            .Must(id => id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            .WithMessage("The install id may hold only letters, digits, dots, hyphens and underscores.")
            .When(x => x.InstallId is not null, ApplyConditionTo.CurrentValidator);
        RuleFor(x => x.Token)
            .NotEmpty()
            .MaximumLength(ColumnLengths.AppPushToken.Token)
            .Must(token => token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit))
            .WithMessage("The token must be hex, two characters for each byte.")
            .When(x => x.Token is not null, ApplyConditionTo.CurrentValidator);
        RuleFor(x => x.Environment)
            .MaximumLength(ColumnLengths.AppPushToken.Environment)
            .Must(environment => environment is not null && Environments.Contains(environment))
            .WithMessage("The environment must be sandbox or production.");
        RuleFor(x => x.AppId).NotEmpty().MaximumLength(ColumnLengths.AppPushToken.AppId);
    }

    private static bool IsLiveActivity(string? kind) => kind is not null && AppPushTokenKinds.IsLiveActivity(kind);
}
