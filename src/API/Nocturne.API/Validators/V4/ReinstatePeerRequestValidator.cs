using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="ReinstatePeerRequest"/>: as many key ids as an identity document may list,
/// each in the exact shape of one.
/// </summary>
public class ReinstatePeerRequestValidator : AbstractValidator<ReinstatePeerRequest>
{
    public ReinstatePeerRequestValidator()
    {
        RuleFor(x => x.KeyIds).NotEmpty().Must(ids => ids.Count <= PeerIdentityDocumentCheck.MaxKeys);
        RuleForEach(x => x.KeyIds).MaximumLength(PeerJws.KeyIdLength).Must(PeerJws.IsKeyId);
    }
}
