using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;

namespace Nocturne.API.Filters;

/// <summary>
/// Gives a v3 create or replace its <c>date</c> in Unix milliseconds before the body is bound, as
/// Nightscout 15.0.9's <c>parseDate</c> does (<c>lib/api3/generic/collection.js</c>). A client may also send
/// Unix seconds or ISO 8601 text, whose offset becomes a missing <c>utcOffset</c>.
/// </summary>
/// <remarks>
/// A body whose <c>date</c> is already in milliseconds, is absent, or gives no time that can be stored, reaches the action as it was sent.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class V3UploadDateAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.HasJsonContentType())
        {
            request.EnableBuffering();
            var body = await ReadAsync(request, context.HttpContext.RequestAborted);
            request.Body.Position = 0;

            if (body is { } document && WithDateInMills(document) is { } rewritten)
            {
                request.Body = new MemoryStream(rewritten);
                request.ContentLength = rewritten.Length;
                request.ContentType = "application/json";
            }
        }

        await next();
    }

    /// <summary>The body, or null when it is not JSON, which model binding then refuses.</summary>
    private static async Task<JsonElement?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            return await request.ReadBufferedJsonAsync(ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly long LastStoredMills = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>The document with its <c>date</c> in milliseconds, or null when there is nothing to change.</summary>
    internal static byte[]? WithDateInMills(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object
            || !document.TryGetProperty("date", out var date)
            || (date.ValueKind == JsonValueKind.Number && date.TryGetInt64(out var mills) && mills >= V3UploadTime.MinMills)
            || V3UploadTime.Read(date) is not { } time
            || time.Mills > LastStoredMills)
            return null;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.EnumerateObject())
            {
                if (!property.NameEquals("date"))
                    property.WriteTo(writer);
            }

            writer.WriteNumber("date", time.Mills);
            if (!document.TryGetProperty("utcOffset", out _))
                writer.WriteNumber("utcOffset", time.Offset);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
