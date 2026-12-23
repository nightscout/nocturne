namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row that keeps the <see cref="Core.Models.WriteBackFingerprint"/> of each upstream
/// document of its record a pull may bring back as an echo, in the list
/// <see cref="Core.Models.WriteBackFingerprint.Stored"/> describes. Null until write-back begins an edit of
/// the row's record onto a document upstream holds, or upstream accepts a send of it; whether upstream
/// accepted one is <see cref="Core.Models.WriteBackFingerprint.SendAccepted"/>, which a query reads through
/// <see cref="Repositories.V4.WriteBackSendAcceptedQuery.WhereSendAccepted{T}"/>. Storage only; written through
/// <see cref="Core.Contracts.Treatments.IWriteBackSends"/>.
/// </summary>
public interface IWriteBackFingerprinted : IIdentified
{
    string? WriteBackSentFingerprint { get; set; }
}

/// <summary>
/// An <see cref="IWriteBackFingerprinted"/> row named by its legacy id, which also says whether a live write
/// touched it (<see cref="IWriteBackTracked.WrittenLive"/>).
/// </summary>
public interface IWriteBackSent : IWriteBackTracked, IWriteBackFingerprinted;
