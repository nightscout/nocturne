using FluentValidation;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertPeerKeyBlockRequest"/>: a key id in the exact shape of one. Anything
/// else, a cut-off or padded copy of an id among them, would be stored and block nothing.
/// </summary>
public class UpsertPeerKeyBlockRequestValidator : AbstractValidator<UpsertPeerKeyBlockRequest>
{
    public UpsertPeerKeyBlockRequestValidator()
    {
        RuleFor(x => x.KeyId).MaximumLength(PeerJws.KeyIdLength).Must(PeerJws.IsKeyId);
    }
}
