using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Treatments;

/// <summary>The id a document sent to replace a treatment is written under.</summary>
internal static class ReplacedTreatmentId
{
    /// <summary>
    /// <paramref name="documentId"/>, the document's own, when the treatment that <paramref name="routeId"/> names is
    /// served under it, else <paramref name="routeId"/>. A client that read a meal by the id of its carbs sends back the
    /// meal, whose insulin would be a second dose if it were stored with the carbs
    /// (<see cref="ITreatmentService.GetTreatmentToEditAsync"/>).
    /// </summary>
    public static async Task<string> OfAsync(
        ITreatmentService treatments, string routeId, string? documentId, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(documentId) && documentId != routeId
        && await treatments.GetTreatmentByIdAsync(routeId, ct) is { Id: { } served }
        && (documentId == served || documentId == MongoObjectId.Coerce(served))
            ? served
            : routeId;
}
