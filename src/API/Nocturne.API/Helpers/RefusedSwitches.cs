using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// The treatments of an upload that <see cref="ProfileSwitchWriteScopeGuard"/> refused while the rest was
/// stored: a refusal of the whole upload would make its sender send the same insulin and carbs again without end.
/// </summary>
internal static class RefusedSwitches
{
    private static IEnumerable<BulkWriteRejection<Treatment>> Of(IReadOnlyList<Treatment> uploaded, IReadOnlySet<Treatment> refused) =>
        uploaded
            .Select((treatment, index) => new BulkWriteRejection<Treatment>(index, treatment, ProfileSwitchWriteScopeGuard.RefusalReason))
            .Where(rejection => refused.Contains(rejection.Record));

    /// <summary>Logs the refused ones and keeps them in the rejected uploads, where the owner sees them.</summary>
    public static async Task KeepAsync(
        IRejectedUploadRecorder? recorder, ILogger logger, IReadOnlyList<Treatment> uploaded, IReadOnlySet<Treatment> refused)
    {
        if (refused.Count == 0)
            return;

        logger.LogWarning(
            "Stored {Stored} treatments of an upload and refused {Refused} profile switches: the sender may not change therapy settings",
            uploaded.Count - refused.Count, refused.Count);
        if (recorder is not null)
            await recorder.RecordTreatmentsAsync([.. Of(uploaded, refused)], CancellationToken.None);
    }

    /// <summary><paramref name="stored"/> with each refused treatment at the place it was sent in.</summary>
    public static Treatment[] InSubmittedOrder(
        Treatment[] stored, IReadOnlyList<Treatment> uploaded, IReadOnlySet<Treatment> refused)
    {
        if (refused.Count == 0)
            return stored;

        var echo = new List<Treatment>(stored);
        foreach (var rejection in Of(uploaded, refused))
            echo.Insert(Math.Min(rejection.Index, echo.Count), TreatmentEcho.Refused(rejection.Record, rejection.Reason));

        return [.. echo];
    }
}
