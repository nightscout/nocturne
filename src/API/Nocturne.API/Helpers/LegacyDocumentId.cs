using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// The <c>_id</c> a v1 write of a device status, a profile, a food or an activity may name, as Nightscout 15.0.9's
/// <c>objectid-validation.js</c> checks it. A client told 200 for any other would take a mistyped id as found.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout takes 24 hex digits alone. A uuid is taken too, since Nocturne serves its own
/// records under one and an editor writes the document back. Treatments and entries take any id: AAPS and Trio name
/// theirs by uuids and texts, which Nightscout moves to <c>identifier</c>. Empty text, which Nightscout refuses, is
/// read as no id.
/// </remarks>
internal static class LegacyDocumentId
{
    internal static bool IsValid(string? id) => string.IsNullOrEmpty(id) || MongoObjectId.IsObjectIdAnyCase(id) || LegacyIdCase.IsUuidShaped(id);

    /// <summary>The 400 for the first document of an object or array body whose <c>_id</c> is no id, or null when there is none.</summary>
    internal static BadRequestObjectResult? RefusalOf(JsonElement body)
    {
        var documents = body.ValueKind == JsonValueKind.Array ? body.EnumerateArray() : Enumerable.Repeat(body, 1);
        foreach (var document in documents)
        {
            if (document.ValueKind != JsonValueKind.Object)
                continue;

            // In any case, as the models bind it, and raw, since a text that escapes half of a surrogate pair cannot be
            // read as a string.
            foreach (var id in document.EnumerateObject()
                         .Where(p => p.Name.Equals("_id", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.Null)
                         .Select(p => p.Value))
            {
                if (id.ValueKind != JsonValueKind.String || !IsValid(id.GetRawText()[1..^1]))
                    return Refusal(id.GetRawText().Trim('"'));
            }
        }

        return null;
    }

    internal static BadRequestObjectResult Refusal(string id) => new(new
    {
        status = StatusCodes.Status400BadRequest,
        message = "Invalid _id format",
        description = $"Must be 24-character hex string or omit for auto-generation. Got: {id}",
    });
}
