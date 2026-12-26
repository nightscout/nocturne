using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// Runs a v4 edit, delete or restore of records v1 and v3 may serve as treatments, or as part of one, through
/// <see cref="ITreatmentService.AnnouncingRowsAsync{T}"/>, which tells their clients what it changed.
/// </summary>
internal static class TreatmentRowAnnouncement
{
    /// <param name="controller">The controller whose request supplies the service.</param>
    /// <param name="recordType">The records' type; one no treatment is served from is only written.</param>
    /// <param name="ids">The rows the write names.</param>
    /// <param name="write">The edit, delete or restore.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="joins">The correlation id an edit moves the rows to, if any.</param>
    internal static Task<T> AnnouncingRowsAsync<T>(
        this ControllerBase controller, Type recordType, Func<Task<IReadOnlyCollection<Guid>>> ids, Func<Task<T>> write,
        CancellationToken ct, Guid? joins = null) =>
        controller.HttpContext?.RequestServices is { } services
            ? services.GetRequiredService<ITreatmentService>().AnnouncingRowsAsync(recordType, ids, write, joins, ct)
            : write();

    /// <inheritdoc cref="AnnouncingRowsAsync{T}(ControllerBase, Type, Func{Task{IReadOnlyCollection{Guid}}}, Func{Task{T}}, CancellationToken, Guid?)"/>
    internal static Task<T> AnnouncingRowsAsync<T>(
        this ControllerBase controller, Type recordType, IReadOnlyCollection<Guid> ids, Func<Task<T>> write, CancellationToken ct,
        Guid? joins = null) =>
        controller.AnnouncingRowsAsync(recordType, () => Task.FromResult(ids), write, ct, joins);
}
