using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// The temp basals of unknown rate among served treatments, for a reader that works on treatments and has no way to
/// show an unknown rate. It leaves them out, and each still ends the temp basal of the same uploader it replaced.
/// </summary>
/// <param name="temps">The temp basals whose rate is unknown.</param>
public sealed class UnknownTempBasals(IEnumerable<Treatment> temps)
{
    private readonly ILookup<string, TempBasal> _byUploader =
        temps.ToLookup(UploaderOf, temp => RecordOf(temp, rate: null), StringComparer.Ordinal);

    /// <summary>
    /// The minutes <paramref name="known"/> ran before one of unknown rate replaced it, on the rule of
    /// <see cref="StatisticsService.ClipOverlappingTempBasals"/>. One that starts with it does not replace it.
    /// </summary>
    /// <remarks>
    /// The uploaders are told apart before the clip. The clip ranks devices by all their records, and it gets only
    /// one known record here, so a device on the records would let an unknown temp cover it.
    /// </remarks>
    public double MinutesOf(Treatment known)
    {
        var minutes = known.Duration ?? 0;
        var unknown = _byUploader[UploaderOf(known)];
        if (minutes <= 0 || !unknown.Any())
            return minutes;

        var record = RecordOf(known, rate: 0);
        var end = record.EndMills!.Value;
        var ranTo = StatisticsService.ClipOverlappingTempBasals([.. unknown, record], PumpSuspensions.None, end)
            .Where(piece => piece.DeliveredRate() is not null)
            .Select(piece => piece.EndMills!.Value)
            .FirstOrDefault(end);
        return ranTo == end ? minutes : (ranTo - record.StartMills) / 60_000.0;
    }

    /// <summary>Who uploaded <paramref name="temp"/>; empty when it does not say.</summary>
    private static string UploaderOf(Treatment temp) =>
        temp.EnteredBy is { Length: > 0 } enteredBy ? enteredBy : UploadedAppFields.DeviceOf(temp) ?? string.Empty;

    private static TempBasal RecordOf(Treatment temp, double? rate) => new()
    {
        StartTimestamp = temp.Mills.ToUtcDateTime(),
        EndTimestamp = (temp.Mills + (long)(Math.Max(temp.Duration ?? 0, 0) * 60_000)).ToUtcDateTime(),
        Rate = rate,
    };
}
