using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Health;

/// <summary>The fluid intake records, broadcasting each committed write.</summary>
public interface IFluidIntakeService
{
    /// <summary>A page of records newest first, limited to those taken in <c>[from, to]</c>.</summary>
    Task<IEnumerable<FluidIntake>> GetFluidIntakesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records taken in <c>[from, to)</c>, oldest first. A <see langword="null"/> <paramref name="count"/>
    /// returns every record in the range.
    /// </summary>
    Task<IEnumerable<FluidIntake>> GetFluidIntakesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default);

    Task<FluidIntake?> GetFluidIntakeByIdAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Stores the records. A <see cref="WriteOrigin.Backfill"/> create is not broadcast.</summary>
    Task<IEnumerable<FluidIntake>> CreateFluidIntakesAsync(
        IEnumerable<FluidIntake> intakes,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    Task<FluidIntake?> UpdateFluidIntakeAsync(string id, FluidIntake intake, CancellationToken cancellationToken = default);

    Task<bool> DeleteFluidIntakeAsync(string id, CancellationToken cancellationToken = default);
}
