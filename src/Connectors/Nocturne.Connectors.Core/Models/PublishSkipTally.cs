using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
/// The records the publishers in one scope left unwritten: because the user had deleted them, because a
/// value in them could never be stored, or because a row of another source holds their legacy id. Scoped
/// with the publishers, so every publisher a sync calls adds to the one count
/// <see cref="Interfaces.IConnectorPublisher.SkippedDeleted"/>, <see cref="Interfaces.IConnectorPublisher.Refused"/>
/// and <see cref="Interfaces.IConnectorPublisher.HeldByAnotherSource"/> report.
/// </summary>
public sealed class PublishSkipTally : IHeldByAnotherSourceTally
{
    private int _skippedDeleted;

    public int SkippedDeleted => Volatile.Read(ref _skippedDeleted);

    public void AddSkippedDeleted(int count)
    {
        if (count > 0)
            Interlocked.Add(ref _skippedDeleted, count);
    }

    private int _refused;

    public int Refused => Volatile.Read(ref _refused);

    public void AddRefused(int count)
    {
        if (count > 0)
            Interlocked.Add(ref _refused, count);
    }

    private int _heldByAnotherSource;

    public int HeldByAnotherSource => Volatile.Read(ref _heldByAnotherSource);

    public void AddHeldByAnotherSource(int count) => Interlocked.Add(ref _heldByAnotherSource, count);
}
