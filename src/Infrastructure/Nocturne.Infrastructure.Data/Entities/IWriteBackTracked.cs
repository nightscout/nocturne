namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A legacy-keyed row that records whether a live write (<c>WriteOrigin.Live</c>) write-back may send has
/// touched it. Nightscout write-back fires only on live writes and sends no document the Nightscout
/// connector pulled, so a row no other live write has touched, such as one only a Nightscout migration
/// imported, was never sent upstream, and a copy of it pulled back is the upstream's own record rather
/// than the row's write-back echo. It does not say that upstream accepted a send: the fingerprint of
/// <see cref="IWriteBackFingerprinted"/> does, and for a device status <see cref="IWriteBackSentId"/>. Storage
/// only, like <see cref="IUpstreamFingerprinted"/>; set on save under <see cref="LiveWriteScope"/>, cleared only
/// when the row is handed to another record
/// (<see cref="Core.Contracts.Treatments.IDecomposedTreatmentKeys.HandOverAsync"/>).
/// </summary>
public interface IWriteBackTracked : ILegacyIdentified
{
    bool WrittenLive { get; set; }
}
