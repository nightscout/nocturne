using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;

namespace Nocturne.API.Filters;

/// <summary>
/// Reads the time forms of Nightscout 15.0.9's v3 create and replace that model binding does not
/// (<see cref="V3UploadTime"/>): <c>date</c> becomes Unix milliseconds, with a missing <c>utcOffset</c> taken from
/// its text, and a <c>created_at</c> that names another time than <c>date</c>, or that is a number, becomes the ISO
/// 8601 text of <c>date</c>, or of its own time when <c>date</c> gives none.
/// </summary>
/// <remarks>
/// A body with nothing to change reaches the action as it was sent, as does an array, which Nightscout does not
/// take.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class V3UploadDateAttribute : Attribute, IAsyncResourceFilter
{
    private static readonly long LastStoredMills = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (IsJson(request))
        {
            request.EnableBuffering();
            var rewritten = await RewriteAsync(request, context.HttpContext.RequestAborted);
            request.Body.Position = 0;

            if (rewritten is not null)
            {
                request.Body = new MemoryStream(rewritten);
                request.ContentLength = rewritten.Length;
                request.ContentType = "application/json";
            }
        }

        await next();
    }

    /// <summary>Whether the JSON input formatter takes the body, which is also so for <c>text/json</c>.</summary>
    private static bool IsJson(HttpRequest request) =>
        request.HasJsonContentType()
        || (MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            && type.MediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase));

    /// <summary>The body to bind in place of the sent one, or null for the sent one, which binding refuses when it cannot be read.</summary>
    private static async Task<byte[]?> RewriteAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            return WithReadableTimes(await request.ReadBufferedJsonAsync(ct));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string holds half of a surrogate pair.
            return null;
        }
    }

    private static byte[]? WithReadableTimes(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object)
            return null;

        var date = DateToRewrite(document);
        var createdAt = CreatedAtToRewrite(document);
        if (date is null && createdAt is null)
            return null;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.EnumerateObject())
            {
                if (!(date is not null && property.NameEquals("date"))
                    && !(createdAt is not null && property.NameEquals("created_at")))
                    property.WriteTo(writer);
            }

            if (date is { } time)
            {
                writer.WriteNumber("date", time.Mills);
                if (!document.TryGetProperty("utcOffset", out _))
                    writer.WriteNumber("utcOffset", time.Offset);
            }

            if (createdAt is not null)
                writer.WriteString("created_at", createdAt);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static (long Mills, int Offset)? DateToRewrite(JsonElement document) =>
        document.TryGetProperty("date", out var date)
        && !(date.ValueKind == JsonValueKind.Number && date.TryGetInt64(out var mills) && mills >= V3UploadTime.MinMills)
            ? Storable(date)
            : null;

    private static string? CreatedAtToRewrite(JsonElement document)
    {
        if (!document.TryGetProperty("created_at", out var createdAt)
            || createdAt.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
            return null;

        var sent = Storable(createdAt);
        var isText = createdAt.ValueKind == JsonValueKind.String && !V3UploadTime.IsNumber(createdAt.GetString()!);
        var time = (document.TryGetProperty("date", out var date) ? Storable(date) : null) ?? (isText ? null : sent);
        return time is not { Mills: var mills } || (isText && sent?.Mills == mills)
            ? null
            : IsoTimestamp.FromUnixMilliseconds(mills);
    }

    private static (long Mills, int Offset)? Storable(JsonElement value) =>
        V3UploadTime.Read(value) is { } time && time.Mills <= LastStoredMills ? time : null;
}
