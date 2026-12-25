using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Models.Requests.V4;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// How a bulk endpoint names what it takes, in the two places a rejection message needs it:
/// <c>"Bolus data is required"</c> and <c>"limited to 1000 boluses per request"</c>.
/// </summary>
public readonly record struct V4BulkNaming(string Subject, string Plural);

/// <summary>
/// The checks a V4 bulk create-or-update endpoint runs over its payload before it maps or
/// persists anything.
/// </summary>
public static class V4BulkValidation
{
    /// <summary>
    /// Maximum records one bulk create-or-update request may carry.
    /// </summary>
    /// <remarks>
    /// Flat-record bulks share this ceiling; a shape whose items nest collections passes its own
    /// lower one to <see cref="ValidateBulkSize{TRequest}"/>.
    /// </remarks>
    public const int MaxItems = 1000;

    /// <summary>
    /// Rejects a payload that is absent, empty, or longer than <paramref name="maxItems"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="subject"/> is the payload's name as it opens the empty-payload message
    /// ("Bolus"); <paramref name="plural"/> names many items ("boluses").
    /// </remarks>
    /// <returns>The error response to return, or <c>null</c> when the payload is usable.</returns>
    public static ObjectResult? ValidateBulkSize<TRequest>(
        this ControllerBase controller,
        IReadOnlyList<TRequest>? requests,
        string subject,
        string plural,
        int maxItems = MaxItems)
    {
        if (requests is not { Count: > 0 })
            return controller.BadRequestProblem($"{subject} data is required");

        if (requests.Count > maxItems)
            return controller.BadRequestProblem($"Bulk operations are limited to {maxItems} {plural} per request");

        return null;
    }

    /// <summary>
    /// Rejects a payload that is empty or longer than <see cref="MaxItems"/>, then runs the registered
    /// <see cref="IValidator{T}"/> over each item through <see cref="ValidateEachAsync{TRequest}"/>.
    /// </summary>
    /// <param name="controller">The controller answering the request.</param>
    /// <param name="requests">The payload as bound from the body.</param>
    /// <param name="subject">The payload's name, as it opens the empty-payload message ("Bolus").</param>
    /// <param name="plural">Many items ("boluses").</param>
    /// <param name="ct">Cancels the per-item validation.</param>
    /// <returns>The error response to return, or <c>null</c> when the payload is usable.</returns>
    public static async Task<ObjectResult?> ValidateBulkAsync<TRequest>(
        this ControllerBase controller,
        IReadOnlyList<TRequest>? requests,
        string subject,
        string plural,
        CancellationToken ct = default)
        where TRequest : IBulkUpsertRequest
    {
        if (controller.ValidateBulkSize(requests, subject, plural) is { } invalid)
            return invalid;

        return await controller.ValidateEachAsync(requests!, subject, ct);
    }

    /// <summary>
    /// Rejects a bulk payload that holds a null item, then runs the registered <see cref="IValidator{T}"/>
    /// over each item and rejects the payload at the first one it refuses. A request type with no
    /// validator registered is only checked for null items.
    /// </summary>
    /// <remarks>
    /// FluentValidation's auto-validation filter does not descend into a root-array body, so the
    /// per-item rules of a bulk payload run only where an action calls this. Model binding does not stop
    /// a null item either: nullability is not enforced on the elements of a body. An endpoint whose request
    /// is not an <see cref="IBulkUpsertRequest"/> sizes the payload with
    /// <see cref="ValidateBulkSize{TRequest}"/> first.
    /// </remarks>
    /// <param name="controller">The controller answering the request.</param>
    /// <param name="items">The payload as bound from the body.</param>
    /// <param name="subject">The payload's name, as it opens the rejection message ("Bolus").</param>
    /// <param name="ct">Cancels the per-item validation.</param>
    /// <returns>The error response to return, or <c>null</c> when every item is valid.</returns>
    public static async Task<ObjectResult?> ValidateEachAsync<TRequest>(
        this ControllerBase controller,
        IReadOnlyList<TRequest> items,
        string subject,
        CancellationToken ct = default)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index] is null)
                return controller.BadRequestProblem($"{subject} at index {index} is invalid: it must not be null");
        }

        if (controller.HttpContext?.RequestServices?.GetService(typeof(IValidator<TRequest>)) is not IValidator<TRequest> validator)
            return null;

        for (var index = 0; index < items.Count; index++)
        {
            var result = await validator.ValidateAsync(items[index], ct);
            if (result.IsValid)
                continue;

            var failure = result.Errors[0];
            return controller.BadRequestProblem($"{subject} at index {index} is invalid: {failure.PropertyName}: {failure.ErrorMessage}");
        }

        return null;
    }
}
