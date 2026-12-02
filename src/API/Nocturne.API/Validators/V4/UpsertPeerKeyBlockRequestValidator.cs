using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="UpsertPeerKeyBlockRequest"/>: a key id no longer than a key id is.</summary>
public class UpsertPeerKeyBlockRequestValidator : AbstractValidator<UpsertPeerKeyBlockRequest>
{
    public UpsertPeerKeyBlockRequestValidator()
    {
        RuleFor(x => x.KeyId).NotEmpty().MaximumLength(PeerJws.KeyIdLength);
    }
}
