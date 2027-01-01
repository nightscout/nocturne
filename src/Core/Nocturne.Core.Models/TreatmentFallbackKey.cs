namespace Nocturne.Core.Models;

/// <summary>
/// The selector a treatment write is matched by when it carries no <c>identifier</c> and no <c>_id</c>,
/// as Nightscout v15.0.9's <c>lib/server/treatment-fallback-key.js</c> builds it.
/// </summary>
/// <remarks>
/// A write that names a client id (<c>syncIdentifier</c>, <c>id</c>, <c>uuid</c> or <c>NSCLIENT_ID</c>)
/// matches a record that holds each one it names, so a re-send updates its record in place and a record
/// with another id is kept beside it. A write that names none matches only a record that names none.
/// With <c>withAmounts</c> (the v1 storage; the socket's <c>dbAdd</c> does not), a write that names no
/// client id also needs the same <c>carbs</c> and <c>insulin</c>, a zero counting as none as the v1
/// storage drops it.
/// The key also wants no <c>identifier</c> on a record when the write names no client id, but every
/// treatment Nocturne serves carries its <c>_id</c> as its <c>identifier</c>, so it is not read.
/// Upstream compares <c>created_at</c> as stored text; Nocturne compares the stored instant, so two
/// spellings of one instant match here where upstream would store both.
/// </remarks>
public static class TreatmentFallbackKey
{
    private static IReadOnlyList<string?> ClientIds(Treatment treatment) =>
        [TreatmentClientId.NonEmpty(treatment.SyncIdentifier), .. TreatmentClientId.AllOf(treatment)];

    public static bool Matches(Treatment write, Treatment stored, bool withAmounts)
    {
        if (stored.Mills != write.Mills || stored.EventType != write.EventType)
            return false;

        var sent = ClientIds(write);
        var held = ClientIds(stored);
        if (sent.Any(id => id is not null))
            return sent.Zip(held).All(pair => pair.First is null || pair.First == pair.Second);

        return held.All(id => id is null)
            && (!withAmounts || HasSameAmounts(write, stored));
    }

    private static bool HasSameAmounts(Treatment write, Treatment stored) =>
        Amount(write.Carbs) == Amount(stored.Carbs) && Amount(write.Insulin) == Amount(stored.Insulin);

    /// <summary>
    /// Whether a v3 create that names no document is of the one <paramref name="stored"/> is, as Nightscout 15.0.9's
    /// v3 API derives an identifier from the device, the time and the event type
    /// (<c>lib/api3/shared/operationTools.js</c>), so an upload repeated with another dose replaces the first.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout refuses the second of two apps that send the same time and event type with no
    /// device. Here each keeps its treatment, since a refusal would lose a dose.
    /// A stored treatment with no device or app, as a v1 write leaves it, takes a sent one of the same dose; another
    /// dose is another uploader's. A write with none is not of a stored treatment that has one.
    /// Nor is a dose of insulin alone the same as one of carbs alone: AAPS uploads the two of one meal as a document
    /// each, which can have one event type and time. That holds too once the insulin is served with food that was sent
    /// apart from it (<see cref="Treatment.CarbsSentApart"/>).
    /// </remarks>
    public static bool IsSameV3Document(Treatment write, Treatment stored) =>
        Matches(write, stored, withAmounts: !IsSameUploader(write, stored))
        && !AreHalvesOfAMeal(write, stored)
        && !IsOneHalfOf(stored, write)
        && (DeviceOf(stored) is not { } device || device == DeviceOf(write))
        && (AppOf(stored) is not { } app || app == AppOf(write));

    /// <summary>
    /// Whether <paramref name="write"/>, matched to a stored treatment by its time, type and amounts, is a bolus that says
    /// nothing of the carbs stored with it. Those at its time would have failed the match, so its meal holds them at
    /// another. A bolus that names a client id names its meal, and a document of that without carbs takes them out.
    /// </summary>
    public static bool LeavesCarbs(Treatment write) =>
        HoldsOnlyInsulin(write) && ClientIds(write).All(id => id is null);

    /// <summary>
    /// <see cref="LeavesCarbs"/> for a match by <see cref="IsSameV3Document"/>, which does not compare the amounts of one
    /// uploader's documents.
    /// </summary>
    public static bool LeavesCarbsOf(Treatment write, Treatment stored) =>
        LeavesCarbs(write) && stored.Insulin == write.Insulin;

    /// <summary>
    /// How far the amounts of <paramref name="stored"/> are from those of <paramref name="write"/>: none, only by carbs the
    /// write says nothing of (<see cref="LeavesCarbsOf"/>), or more. Of several treatments that <see cref="IsSameV3Document"/>
    /// takes for the one sent, the nearest is it: replacing another would lose that dose and count the sent one twice.
    /// </summary>
    public static int DoseDistance(Treatment write, Treatment stored) =>
        HasSameAmounts(write, stored) ? 0 : LeavesCarbsOf(write, stored) ? 1 : 2;

    private static bool AreHalvesOfAMeal(Treatment one, Treatment other) =>
        (HoldsOnlyInsulin(one) && HoldsOnlyCarbs(other)) || (HoldsOnlyCarbs(one) && HoldsOnlyInsulin(other));

    private static bool IsOneHalfOf(Treatment meal, Treatment write) =>
        meal.CarbsSentApart is { } carbs
        && (HoldsOnlyCarbs(write)
            || (HoldsOnlyInsulin(write) && ColumnText.DeviceOrApp(carbs.App) is { } app && app == AppOf(write)));

    private static bool HoldsOnlyInsulin(Treatment treatment) => HoldsInsulin(treatment) && !HoldsFood(treatment);

    private static bool HoldsOnlyCarbs(Treatment treatment) => HoldsFood(treatment) && !HoldsInsulin(treatment);

    private static bool HoldsInsulin(Treatment treatment) =>
        treatment.Insulin is > 0 || treatment.UnreadDoses.HasFlag(UnreadDoses.Insulin);

    public static bool HoldsFood(Treatment treatment) =>
        treatment.Carbs is > 0 || treatment.Fat is > 0 || treatment.Protein is > 0 || treatment.UnreadDoses.HasFlag(UnreadDoses.Carbs);

    /// <summary>Whether both name the same device and app, or both name none.</summary>
    public static bool IsSameUploader(Treatment write, Treatment stored) =>
        DeviceOf(write) == DeviceOf(stored) && AppOf(write) == AppOf(stored);

    /// <summary>
    /// Those of <paramref name="uploads"/> that name the same device, app and author as <paramref name="write"/>, or name
    /// none as it does: of two sources' reports of one dose, the ones it can repeat. Those of its data source come first.
    /// </summary>
    public static IReadOnlyList<Treatment> OfTheApp(Treatment write, IEnumerable<Treatment> uploads) =>
    [
        .. uploads
            .Where(stored => IsSameUploader(write, stored)
                && TreatmentClientId.NonEmpty(write.EnteredBy) == TreatmentClientId.NonEmpty(stored.EnteredBy))
            .OrderByDescending(stored => stored.DataSource == write.DataSource),
    ];

    private static string? DeviceOf(Treatment treatment) => ColumnText.DeviceOrApp(UploadedAppFields.DeviceOf(treatment));

    private static string? AppOf(Treatment treatment) => ColumnText.DeviceOrApp(UploadedAppFields.AppOf(treatment));

    private static double? Amount(double? value) => value is 0 ? null : value;
}
