using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;

namespace Nocturne.API.Filters;

/// <summary>
/// Refuses a JSON body with a 413 once it holds more objects or list items than a real request does,
/// counted as the body is read and so before the rest of it is bound.
/// </summary>
/// <remarks>
/// The body is counted as it leaves decompression.
/// </remarks>
public sealed class JsonBodySizeFilter : IResourceFilter
{
    /// <summary>
    /// Objects in a v1, v2 or v3 body. Nightscout reads 50 MB of JSON, and a record of an uploader takes
    /// about 170 bytes, so this holds what Nightscout would take: more than four years of readings.
    /// </summary>
    public const int MaxLegacyObjects = 500_000;

    /// <summary>
    /// Objects in any other body. The largest hold a year of 5-minute readings, an automatic bolus with its
    /// insulin for each, and the year's carbs: about 320,000.
    /// </summary>
    public const int MaxObjects = 350_000;

    /// <summary>
    /// List items in a body, numbers and texts included. A device status carries about 200 predicted
    /// values, so this holds 25,000 of them.
    /// </summary>
    public const int MaxItems = 5_000_000;

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var request = context.HttpContext.Request;
        if (string.IsNullOrEmpty(request.ContentType))
            return;

        // Read as MVC reads it to choose the formatter and its encoding, which accepts more than
        // MediaTypeHeaderValue does.
        var type = new MediaType(request.ContentType);
        if (!type.SubTypeWithoutSuffix.Equals("json", StringComparison.OrdinalIgnoreCase)
            && !type.SubTypeSuffix.Equals("json", StringComparison.OrdinalIgnoreCase))
            return;

        var items = context.ActionDescriptor.EndpointMetadata.OfType<JsonBodyItemsAttribute>().LastOrDefault()?.Max ?? MaxItems;
        var objects = NightscoutApiPath.Version(request.Path) is null ? MaxObjects : MaxLegacyObjects;
        request.Body = new CountedJsonStream(
            request.Body, objects, items, readsText: IsUtf8(type));
    }

    private static bool IsUtf8(MediaType type)
    {
        try
        {
            return !type.Charset.HasValue || type.Encoding is UTF8Encoding;
        }
        catch (ArgumentOutOfRangeException)
        {
            // MediaType cannot read a type that ends in "charset=".
            return false;
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

/// <summary>Passes <paramref name="inner"/> through and throws a 413 at the read that goes over a limit.</summary>
/// <param name="inner">The body.</param>
/// <param name="maxObjects">The most objects the body may hold.</param>
/// <param name="maxItems">The most list items the body may hold.</param>
/// <param name="readsText">As for <see cref="JsonCounts"/>.</param>
internal sealed class CountedJsonStream(Stream inner, int maxObjects, int maxItems, bool readsText) : Stream
{
    private JsonCounts _counts = new(readsText);

    private void Count(ReadOnlySpan<byte> read)
    {
        _counts.Add(read);
        if (_counts.Objects > maxObjects || _counts.Items > maxItems)
            throw new BadHttpRequestException(
                $"The body holds too many records. Send at most {Math.Min(maxObjects, maxItems)} in one request.",
                StatusCodes.Status413PayloadTooLarge);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Count(buffer[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Count(buffer.Span[..read]);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
