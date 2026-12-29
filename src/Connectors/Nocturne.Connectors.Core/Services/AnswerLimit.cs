using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
/// The most that Nocturne reads of one answer, counted over every <see cref="BoundedStream"/> that shares it:
/// the files of one archive share one.
/// </summary>
/// <remarks>
/// The numbers of records, objects and items are for an answer of many tiny ones, which takes far more memory
/// than its text. A page has at most 10,000 records, and an answer without pages that holds 500,000 is years of
/// readings and longer than <paramref name="maxBytes"/>. The most objects are in a whole profile history: 10,000
/// documents with 400 schedule slots each.
/// </remarks>
/// <param name="maxBytes">The most bytes, after decompression.</param>
/// <param name="readsText">As for <see cref="JsonCounts"/>.</param>
public sealed class AnswerLimit(long maxBytes = HttpClientExtensions.DefaultMaxResponseBytes, bool readsText = true)
{
    internal const int MaxRecords = 500_000;
    internal const int MaxObjects = 5_000_000;
    internal const int MaxItems = 10_000_000;

    private long _bytes;
    private JsonCounts _counts = new(readsText);

    /// <exception cref="HttpRequestException">The answer goes over the limit with <paramref name="read"/>.</exception>
    public void Count(ReadOnlySpan<byte> read)
    {
        _bytes += read.Length;
        if (_bytes > maxBytes)
            throw Exceeded($"The answer is longer than {maxBytes} bytes, the most that Nocturne reads in one answer.");

        _counts.Add(read);
        if (_counts.Records > MaxRecords || _counts.Objects > MaxObjects || _counts.Items > MaxItems)
            throw Exceeded("The answer holds more records than Nocturne reads in one answer.");
    }

    private static HttpRequestException Exceeded(string message) =>
        new(HttpRequestError.ConfigurationLimitExceeded, message);
}
