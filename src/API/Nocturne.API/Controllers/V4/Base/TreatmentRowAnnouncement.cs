using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// Runs a v4 delete or restore of records v1 and v3 may serve as treatments, or as part of one, through
/// <see cref="ITreatmentService.AnnouncingRowsAsync{T}"/>: the repositories tell only v4 clients.
/// </summary>
internal static class TreatmentRowAnnouncement
{
    /// <param name="controller">The controller whose request supplies the service.</param>
    /// <param name="recordType">The records' type; one no treatment is served from is only written.</param>
    /// <param name="ids">The rows the write names.</param>
    /// <param name="write">The delete or restore.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<T> AnnouncingRowsAsync<T>(
        this ControllerBase controller, Type recordType, Func<Task<IReadOnlyCollection<Guid>>> ids, Func<Task<T>> write,
        CancellationToken ct) =>
        controller.HttpContext?.RequestServices is { } services
            ? services.GetRequiredService<ITreatmentService>().AnnouncingRowsAsync(recordType, ids, write, ct)
            : write();

    /// <inheritdoc cref="AnnouncingRowsAsync{T}(ControllerBase, Type, Func{Task{IReadOnlyCollection{Guid}}}, Func{Task{T}}, CancellationToken)"/>
    internal static Task<T> AnnouncingRowsAsync<T>(
        this ControllerBase controller, Type recordType, IReadOnlyCollection<Guid> ids, Func<Task<T>> write, CancellationToken ct) =>
        controller.AnnouncingRowsAsync(recordType, () => Task.FromResult(ids), write, ct);
}
