using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// Whether a date can hold a time a caller sent in Unix milliseconds: one in the years 1 to 9999.
/// </summary>
/// <remarks>
/// A time sent in microseconds is enough to fall outside. A write refuses the record that has such a time and stores
/// the others of the upload, because an uploader that is refused a whole batch sends it again and again. The time is
/// never replaced by another: an old reading dated now would be the current one, and an old dose dated now would count
/// in insulin on board.
/// </remarks>
public static class RepresentableInstant
{
    public static readonly long EarliestMills = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();

    public static readonly long LatestMills = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>The message a write of a refused record is answered with.</summary>
    public const string Message = "The timestamp is not in the years 1 to 9999";

    public static bool Holds(long mills) => mills >= EarliestMills && mills <= LatestMills;

    /// <summary><see cref="Message"/> when no date can hold <paramref name="mills"/>, or null.</summary>
    public static string? RefusalOf(long mills) => Holds(mills) ? null : Message;

    /// <summary>The UTC instant of <paramref name="mills"/>, or null when no date can hold it.</summary>
    public static DateTime? Of(long mills) => Holds(mills) ? mills.ToUtcDateTime() : null;

    /// <summary>
    /// The JSON number <paramref name="value"/> as Unix milliseconds when no date can hold it, cut to the range of Int64,
    /// or null for every other value.
    /// </summary>
    public static long? OutOfRange(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var mills)
        && (mills < EarliestMills || mills >= LatestMills + 1)
            ? (long)mills
            : null;

    /// <summary>The nearest time a date can hold, for a bound of a read.</summary>
    public static long Clamp(long mills) => Math.Clamp(mills, EarliestMills, LatestMills);
}
