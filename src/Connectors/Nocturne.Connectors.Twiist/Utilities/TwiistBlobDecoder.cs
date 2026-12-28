using System.Buffers.Binary;
using System.IO.Compression;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Twiist.Configurations;

namespace Nocturne.Connectors.Twiist.Utilities;

/// <summary>
/// Decodes Twiist binary blobs: base64 -> raw deflate -> fixed-size LE records.
/// </summary>
public static class TwiistBlobDecoder
{
    /// <summary>A flush, which is a stored block without data (5 bytes), and an empty last block.</summary>
    private const int LongestEmptyStream = 7;

    /// <summary>The longest decoded blob: more than three years of records, one every five minutes.</summary>
    public const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Decodes a base64+deflate blob into the bytes of whole records of <paramref name="recordSize"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The blob cannot be decoded, holds nothing, or has a length that does not fit its records: then their size is
    /// another one, and none can be read.
    /// </exception>
    /// <remarks>
    /// A blob cut off between two records gives those before the cut. A stream without its last block is not refused,
    /// because no captured answer shows that twiist writes one.
    /// </remarks>
    private static byte[] DecodeRecords(string base64Data, int recordSize)
    {
        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(base64Data);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("The blob is not base64.", ex);
        }

        // Raw deflate (no zlib header) — use DeflateStream
        using var input = new MemoryStream(compressed);
        using var deflate = new BoundedStream(new DeflateStream(input, CompressionMode.Decompress), new AnswerLimit(MaxBytes));
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        if (output.Length == 0 && compressed.Length > LongestEmptyStream)
            throw new InvalidDataException("The blob ends before its first byte of data.");
        if (output.Length % recordSize != 0)
            throw new InvalidDataException($"The blob holds {output.Length} bytes, which are no whole records of {recordSize}.");

        return output.ToArray();
    }

    /// <summary>
    /// Parses glucose records from a decoded blob.
    /// Each record is 8 bytes: u32 timestamp (seconds since 2008-01-01) + u32 mgdl*100.
    /// </summary>
    public static IReadOnlyList<GlucoseRecord> ParseGlucoseRecords(string? base64Data)
    {
        if (string.IsNullOrEmpty(base64Data))
            return [];

        var data = DecodeRecords(base64Data, 8);
        var records = new List<GlucoseRecord>(data.Length / 8);
        for (var i = 0; i < data.Length; i += 8)
        {
            var epochSeconds = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i));
            var mgdlX100 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 4));

            var timestamp = TwiistConstants.BlobEpoch.AddSeconds(epochSeconds);
            var mgdl = mgdlX100 / 100.0;

            records.Add(new GlucoseRecord(timestamp, mgdl));
        }

        return records;
    }

    /// <summary>
    /// Parses insulin delivery records from a decoded blob.
    /// Each record is 10 bytes: u32 start_ts + u32 end_ts + i16 delta_uhr*100.
    /// Delta represents deviation from scheduled basal rate.
    /// </summary>
    public static IReadOnlyList<InsulinDeliveryRecord> ParseInsulinDeliveryRecords(string? base64Data)
    {
        if (string.IsNullOrEmpty(base64Data))
            return [];

        var data = DecodeRecords(base64Data, 10);
        var records = new List<InsulinDeliveryRecord>(data.Length / 10);
        for (var i = 0; i < data.Length; i += 10)
        {
            var startEpoch = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i));
            var endEpoch = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 4));
            var deltaX100 = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i + 8));

            var start = TwiistConstants.BlobEpoch.AddSeconds(startEpoch);
            var end = TwiistConstants.BlobEpoch.AddSeconds(endEpoch);
            var deltaUhr = deltaX100 / 100.0;

            records.Add(new InsulinDeliveryRecord(start, end, deltaUhr));
        }

        return records;
    }
}

/// <summary>
/// A decoded glucose record from the Twiist binary blob.
/// </summary>
public readonly record struct GlucoseRecord(DateTime Timestamp, double Mgdl);

/// <summary>
/// A decoded insulin delivery record from the Twiist binary blob.
/// Delta represents the deviation from the scheduled basal rate in U/hr.
/// </summary>
public readonly record struct InsulinDeliveryRecord(DateTime Start, DateTime End, double DeltaUhr);
