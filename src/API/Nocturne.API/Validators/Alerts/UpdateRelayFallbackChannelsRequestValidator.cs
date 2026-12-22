using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Validators.Alerts;

/// <summary>
/// Validates <see cref="UpdateRelayFallbackChannelsRequest"/>: at most <see cref="MaxChannels"/>
/// channels, each checked by <see cref="RelayFallbackChannelDtoValidator"/>.
/// </summary>
public class UpdateRelayFallbackChannelsRequestValidator : AbstractValidator<UpdateRelayFallbackChannelsRequest>
{
    internal const int MaxChannels = 5;

    public UpdateRelayFallbackChannelsRequestValidator()
    {
        RuleFor(x => x.Channels).NotNull()
            .Must(c => c is null || c.Count <= MaxChannels)
            .WithMessage($"At most {MaxChannels} fallback channels can be set.");

        RuleForEach(x => x.Channels).NotNull().SetValidator(new RelayFallbackChannelDtoValidator());
    }
}
