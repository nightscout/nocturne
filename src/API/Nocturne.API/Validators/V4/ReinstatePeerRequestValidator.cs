using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="ReinstatePeerRequest"/>: as many key ids as an identity document may list,
/// each no longer than a key id is.
/// </summary>
public class ReinstatePeerRequestValidator : AbstractValidator<ReinstatePeerRequest>
{
    /// <summary>The length of a SHA-256 thumbprint in base64url.</summary>
    internal const int KeyIdLength = 43;

    public ReinstatePeerRequestValidator()
    {
        RuleFor(x => x.KeyIds).NotEmpty().Must(ids => ids.Count <= PeerIdentityDocumentCheck.MaxKeys);
        RuleForEach(x => x.KeyIds).NotEmpty().MaximumLength(KeyIdLength);
    }
}
