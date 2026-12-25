using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Validators.Alerts;

/// <summary>
/// Validates one <see cref="RelayFallbackChannelDto"/>: a kind a fallback may use
/// (<see cref="RelayFallbackChannel.Allowed"/>) with a destination of that kind.
/// </summary>
public class RelayFallbackChannelDtoValidator : AbstractValidator<RelayFallbackChannelDto>
{
    private const int MaxDestinationLength = 500;

    public RelayFallbackChannelDtoValidator()
    {
        RuleFor(c => c.ChannelType)
            .Must(RelayFallbackChannel.Allowed.Contains)
            .WithMessage("This kind of channel cannot be a fallback channel.");

        RuleFor(c => c.Destination)
            .NotEmpty()
            .MaximumLength(MaxDestinationLength);

        RuleFor(c => c.Destination)
            .Must(d => Guid.TryParse(d, out _))
            .When(c => c.ChannelType == ChannelType.InApp)
            .WithMessage("An in-app fallback names a member.");

        RuleFor(c => c.Destination)
            .Must(d => Uri.TryCreate(d?.Trim(), UriKind.Absolute, out var uri)
                       && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            .When(c => c.ChannelType == ChannelType.Webhook)
            .WithMessage("A webhook fallback needs an http or https URL.");

        RuleFor(c => c.Secret)
            .Must(string.IsNullOrWhiteSpace)
            .When(c => c.ChannelType != ChannelType.Webhook)
            .WithMessage("Only a webhook fallback has a signing secret.");

        RuleFor(c => c.Secret)
            .MaximumLength(AlertRuleChannelWriter.SecretMaxBytes)
            .Must(s => AlertRuleChannelWriter.SecretBytes(s) <= AlertRuleChannelWriter.SecretMaxBytes)
            .WithMessage($"The signing secret must be at most {AlertRuleChannelWriter.SecretMaxBytes} bytes once UTF-8 encoded.");

        RuleFor(c => c.Destination)
            .EmailAddress()
            .When(c => c.ChannelType == ChannelType.ResendEmail)
            .WithMessage("An email fallback needs an email address.");

        RuleFor(c => c.Destination)
            .Must((c, d) => ChannelDestinations.IsWellFormed(c.ChannelType, d))
            .WithMessage(c => $"The destination must be {ChannelDestinations.DescribeDestination(c.ChannelType)}.");
    }
}
