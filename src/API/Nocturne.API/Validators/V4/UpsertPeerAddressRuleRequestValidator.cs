using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertPeerAddressRuleRequest"/>: an address no longer than the
/// <c>peer_address_rules</c> column, and a disposition that is one. Whether the address is a server
/// address at all is for <see cref="PeerAddress"/> to say.
/// </summary>
/// <remarks>
/// The enum is checked here because its JSON converter also reads a number, and a number outside
/// the enum would be stored as written.
/// </remarks>
public class UpsertPeerAddressRuleRequestValidator : AbstractValidator<UpsertPeerAddressRuleRequest>
{
    public UpsertPeerAddressRuleRequestValidator()
    {
        RuleFor(x => x.Address).NotEmpty().MaximumLength(PeerAddress.MaxLength);
        RuleFor(x => x.Disposition).IsInEnum();
    }
}
