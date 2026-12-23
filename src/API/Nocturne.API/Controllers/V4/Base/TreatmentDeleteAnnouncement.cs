using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Services.Treatments;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// Runs a v4 delete of a record v1 and v3 may serve as a treatment, or as part of one, through
/// <see cref="ServedTreatmentDeletes"/>. Every v4 delete of one goes through here: the repositories tell only v4 clients.
/// </summary>
internal static class TreatmentDeleteAnnouncement
{
    /// <param name="controller">The controller whose request supplies the service.</param>
    /// <param name="model">The record's type; one no treatment is served from is only deleted.</param>
    /// <param name="id">The row the delete names, or null when none is stored.</param>
    /// <param name="delete">The delete.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<T> AnnouncingTreatmentDeleteAsync<T>(
        this ControllerBase controller, Type model, Guid? id, Func<Task<T>> delete, CancellationToken ct) =>
        id is { } row && controller.HttpContext?.RequestServices?.GetService<ServedTreatmentDeletes>() is { } deletes
            ? deletes.AnnounceAsync([new StoredTreatmentRow(model, row)], delete, ct)
            : delete();
}
