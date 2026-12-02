using FluentValidation;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="PlatformPolicyUpdate"/>: a peer policy that is one. Why is on
/// <see cref="UpsertPeerAddressRuleRequestValidator"/>.
/// </summary>
public class PlatformPolicyUpdateValidator : AbstractValidator<PlatformPolicyUpdate>
{
    public PlatformPolicyUpdateValidator()
    {
        RuleFor(x => x.PeerPolicy).IsInEnum();
    }
}
