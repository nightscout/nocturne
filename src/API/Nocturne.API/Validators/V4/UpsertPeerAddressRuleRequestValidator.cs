using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertPeerAddressRuleRequest"/>: an address no longer than the
/// <c>peer_address_rules</c> column. Whether it is a server address at all is
/// <see cref="PeerAddress"/>'s to say.
/// </summary>
public class UpsertPeerAddressRuleRequestValidator : AbstractValidator<UpsertPeerAddressRuleRequest>
{
    public UpsertPeerAddressRuleRequestValidator()
    {
        RuleFor(x => x.Address).NotEmpty().MaximumLength(PeerAddress.MaxLength);
    }
}
