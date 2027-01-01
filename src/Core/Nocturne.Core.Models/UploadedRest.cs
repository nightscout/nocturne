using System.Globalization;
using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the top-level fields of an uploaded treatment that no column and no other kept field of its record
/// holds, so the projected treatment, and the document write-back replaces upstream, still have them.
/// </summary>
/// <remarks>
/// They are kept as one object under <see cref="Key"/> in the additional properties of every record the
/// treatment is decomposed into, or in the metadata of its span or profile activation, as its client ids are, so
/// each treatment served from them has the fields once and deleting one record loses none.
/// <para>
/// A field that says again what a column holds is not kept, or an edit of the column would leave it saying the
/// old value: <c>sysTime</c> (the time), <c>icfg</c> (the insulin, <see cref="AapsInsulin"/>), and those Nocturne adds to a temp basal itself. One that spells out the dose in a form no column has
/// (<see cref="RestatesDose"/>) is kept with the dose it was sent with, and served only while the record still
/// has that dose. An <c>isSMB</c> of true is served only while the bolus is still automatic, which it makes it.
/// <c>programmed</c> has a column and restates nothing: it is what the pump was asked for, whatever it delivered.
/// </para>
/// <para>
/// NIGHTSCOUT-COMPAT: the <c>amount</c> of a temp basal, by which Loop says what the pump delivered, is dropped, where
/// Nightscout serves it. A Nocturne that reads it takes it for a dose (<see cref="Treatment.Insulin"/>), and no client uses it.
/// </para>
/// <para>
/// <see cref="IsAnnouncement"/> is kept by one record of the treatment, since a copy of that record in another
/// Nocturne is announced there (<see cref="LeaveAnnouncementToAnother"/>).
/// </para>
/// </remarks>
public static class UploadedRest
{
    /// <summary>The key the fields are kept under.</summary>
    public const string Key = "uploadedRest";

    /// <summary>The key, under <see cref="Key"/>, of the object that holds the fields.</summary>
    public const string FieldsKey = "fields";

    /// <summary>
    /// The member Nocturne's answer to an upload carries when it did not store all of it. Never kept: a client that sends
    /// the answer back corrected would have it served for good.
    /// </summary>
    public const string RefusalMember = "nocturneError";

    private const string DoseKey = "dose";
    private const string IsSmb = "isSMB";

    // Fields a treatment model reads that only some kinds of record have a place for.
    public const string InsulinType = "insulinType";
    public const string Automatic = "automatic";
    public const string Type = "type";
    public const string IsBasalInsulin = "isBasalInsulin";
    private const string BolusCalculatorResult = "bolusCalculatorResult";
    private const string Glucose = "glucose";
    private const string TypeOfGlucose = "glucoseType";
    public const string Units = "units";
    public const string IsAnnouncement = "isAnnouncement";

    /// <summary>
    /// The fields a BG check holds itself. One read as no <paramref name="type"/> does not hold what its uploader
    /// called it, such as the <c>Manual</c> of the Care Portal.
    /// </summary>
    public static IReadOnlyCollection<string> FieldsOfBgCheck(GlucoseType? type) =>
        type is null ? [Glucose, Units] : [Glucose, TypeOfGlucose, Units];

    private static readonly HashSet<string> HeldElsewhere = new(StringComparer.Ordinal)
    {
        TreatmentClientId.Field, TreatmentClientId.NsClientIdField, TreatmentClientId.UuidField,
        UploadedAppFields.AppKey, UploadedAppFields.DeviceKey,
        TempBasalOriginProvenance.OriginField, TempBasalOriginProvenance.EvidenceField, "scheduledRate",
        "_id", "identifier", "sysTime", AapsInsulin.Field, RefusalMember,
    };

    private static readonly HashSet<string> DoseInAnotherForm = new(StringComparer.Ordinal)
    {
        "insulinInjections", "rawRate", "rawDuration", "extendedEmulated",
    };

    /// <summary>Whether the field spells out a dose: xDrip+'s list of injections, Trio's raw pump values, AAPS's extended bolus.</summary>
    public static bool RestatesDose(string name) => DoseInAnotherForm.Contains(name);

    /// <summary>
    /// The fields of <paramref name="replaced"/>, the document an edit takes the place of, that the edit would
    /// lose, since <paramref name="edit"/> is of a record stored before any were kept. A record that keeps some
    /// keeps them all, so one missing there was removed, unless the document is another app's.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, object>> LostBy(Treatment edit, Treatment replaced) =>
        edit.KeepsUploadedRest && edit.LeavesThere is null
            ? []
            : (replaced.AdditionalProperties ?? []).Where(field =>
                IsKeepable(field.Key)
                && (!RestatesDose(field.Key) || StandingOf(edit).Dose == StandingOf(replaced).Dose)
                && !Contradicts(edit, field.Key, field.Value))
                .Concat(edit.BolusCalc is null && replaced.BolusCalc is { } calculated ? [new(UploadedBolusCalc.Field, calculated)] : []);

    /// <summary>
    /// Gives <paramref name="edit"/> the values of <paramref name="replaced"/>, the document it takes the place of, that
    /// a field of the model holds and its record was stored without, as <see cref="LostBy"/> does for the other fields:
    /// a duration (<see cref="Treatment.DurationIsNotKept"/>), a fraction of one, and what the Care Portal sends on a
    /// Combo Bolus. A document of another type or kind of dose says nothing of this one.
    /// </summary>
    public static void TakeLost(Treatment edit, Treatment replaced)
    {
        TakeLeft(edit, replaced);
        if (edit.ExtendedPartIsTakenAway
            || !string.Equals(edit.EventType, replaced.EventType, StringComparison.OrdinalIgnoreCase)
            || edit.Insulin is > 0 != replaced.Insulin is > 0)
            return;

        if (replaced is { HasSetDuration: true, Duration: { } minutes }
            && (edit.DurationIsNotKept ? minutes > 0 : edit.HasSetDuration && edit.Duration == minutes))
        {
            edit.Duration = minutes;
            edit.DurationIsUploaded = true;
        }

        // An extended part was never stored without them.
        if ((edit.KeepsUploadedRest && edit.LeavesThere is null) || ExtendedBolusPart.Of(edit) is not null)
            return;

        edit.IsAnnouncement ??= replaced.IsAnnouncement;
        edit.EnteredInsulin ??= replaced.EnteredInsulin;
        edit.SplitNow ??= replaced.SplitNow;
        edit.SplitExt ??= replaced.SplitExt;
        if (edit.RelativeOnWire is null)
            edit.Relative = replaced.SetRelative;
    }

    /// <summary>Gives <paramref name="edit"/> what it leaves in <paramref name="replaced"/> (<see cref="Treatment.LeavesThere"/>).</summary>
    private static void TakeLeft(Treatment edit, Treatment replaced)
    {
        if (edit.LeavesThere is not { } left)
            return;

        if (left.Insulin && replaced.Insulin is not null)
            (edit.Insulin, edit.EventType) = (replaced.Insulin, replaced.EventType);
        if (left.Carbs && replaced.Carbs is not null)
        {
            (edit.Carbs, edit.EventType) = (replaced.Carbs, replaced.EventType);
            (edit.Fat, edit.Protein, edit.FoodType) = (replaced.Fat, replaced.Protein, replaced.FoodType);
            (edit.AbsorptionTime, edit.CarbTime) = (replaced.AbsorptionTime, replaced.CarbTime);
        }

        if (left.Notes)
            edit.Notes = replaced.Notes;
    }

    /// <summary>Whether the field calls a bolus an SMB that <paramref name="treatment"/> says a person gave.</summary>
    private static bool Contradicts(Treatment treatment, string name, object? value) =>
        name == IsSmb && treatment.Automatic != true && (value is true or JsonElement { ValueKind: JsonValueKind.True });

    /// <summary>MongoDB refuses a stored name of either shape, and one refused document stops a batch.</summary>
    private static bool IsKeepable(string name) =>
        !HeldElsewhere.Contains(name) && name.Length > 0 && name[0] != '$' && !name.Contains('.');

    /// <summary>The dose of <paramref name="bolus"/>, for the fields that restate it.</summary>
    public static string DoseOf(Bolus bolus) => Text(bolus.Insulin) + "/" + Text(bolus.Duration);

    /// <inheritdoc cref="DoseOf(Bolus)"/>
    public static string DoseOf(TempBasal tempBasal) =>
        tempBasal.ExtendedBolusRate is not null ? ExtendedBolusPart.DoseOf(tempBasal) :
        (tempBasal.Percent is { } percent ? Text(percent) + "%" : Text(tempBasal.Rate))
        + "/" + (tempBasal.EndMills - tempBasal.StartMills)?.ToString(CultureInfo.InvariantCulture);

    /// <summary><paramref name="record"/> with the fields <paramref name="treatment"/> has left over, or unchanged when it has none.</summary>
    /// <param name="record">The additional properties kept so far.</param>
    /// <param name="treatment">The treatment as uploaded.</param>
    /// <param name="stored">The model-read fields (<see cref="InsulinType"/> and the like) this kind of record holds itself.</param>
    /// <param name="dose">The dose of the record, or null for a kind that has none, which keeps no field that restates one.</param>
    public static Dictionary<string, object?>? Keep(
        Dictionary<string, object?>? record, Treatment treatment, IReadOnlyCollection<string> stored, string? dose = null)
    {
        Dictionary<string, object?>? rest = null;
        foreach (var (name, value) in treatment.AdditionalProperties ?? [])
        {
            if (IsKeepable(name) && (dose is not null || !RestatesDose(name)))
                rest = KeptField.Add(rest, name, Detached(value));
        }

        Read(InsulinType, treatment.InsulinType);
        Read(Automatic, treatment.Automatic);
        Read(Type, treatment.BolusType);
        Read(IsBasalInsulin, treatment.IsBasalInsulin);
        Read(BolusCalculatorResult, treatment.BolusCalculatorResult);
        Read(IsAnnouncement, treatment.IsAnnouncement);
        // The BG check of the treatment serves them, and a second record with them would be a second fingerstick.
        if (!TreatmentTypes.Is(treatment.EventType, TreatmentTypes.BgCheck) || stored.Contains(Glucose))
        {
            Read(Glucose, treatment.Glucose);
            Read(TypeOfGlucose, treatment.GlucoseType);
            Read(Units, treatment.Units);
        }

        if (rest is null && !treatment.KeepsUploadedRest)
            return record;

        // An edit that took away the last field leaves an empty object, which says there is none to look for upstream.
        rest ??= [];

        var kept = KeptField.Add(null, FieldsKey, rest);
        return KeptField.Add(record, Key, rest.Keys.Any(RestatesDose) ? KeptField.Add(kept, DoseKey, dose) : kept);

        void Read(string name, object? value)
        {
            if (!stored.Contains(name))
                rest = KeptField.Add(rest, name, value);
        }
    }

    /// <summary><paramref name="record"/> as one that keeps every field it was sent with, so one it has not was taken away (<see cref="LostBy"/>).</summary>
    public static Dictionary<string, object?> KeepNoMore(Dictionary<string, object?>? record) =>
        KeptField.Value(record, Key) is not null ? record! : KeptField.Add(record, Key, KeptField.Add(null, FieldsKey, new Dictionary<string, object?>()))!;

    /// <summary>Takes the flag of an announcement from <paramref name="record"/>, whose treatment has it on another record.</summary>
    public static void LeaveAnnouncementToAnother(IReadOnlyDictionary<string, object?>? record)
    {
        if (KeptField.Value(record, Key) is Dictionary<string, object?> kept && KeptField.Value(kept, FieldsKey) is Dictionary<string, object?> fields)
            fields.Remove(IsAnnouncement);
    }

    /// <summary>Whether <paramref name="record"/> holds the flag of an announcement.</summary>
    public static bool HoldsAnnouncement(IReadOnlyDictionary<string, object?>? record) =>
        Fields(record, dose: null) is { } rest && KeptField.Bool(rest, IsAnnouncement) == true;

    /// <summary><paramref name="record"/> with the flag of an announcement, for a copy whose source gives no other field of the rest.</summary>
    public static Dictionary<string, object?> KeepAnnouncement(Dictionary<string, object?>? record) =>
        KeptField.Add(record, Key, KeptField.Add(null, FieldsKey, KeptField.Add(null, IsAnnouncement, true)))!;

    /// <summary>Serves the flag of an announcement that <paramref name="record"/>, one of the records of the treatment, holds.</summary>
    public static void RestoreAnnouncement(Treatment treatment, IReadOnlyDictionary<string, object?>? record)
    {
        if (Fields(record, dose: null) is { } rest)
            treatment.IsAnnouncement ??= KeptField.Bool(rest, IsAnnouncement);
    }

    /// <summary>
    /// Serves what <see cref="Keep"/> kept on <paramref name="treatment"/>, projected from the record. A field the
    /// projection already gave it stays as it is.
    /// </summary>
    public static void Restore(Treatment treatment, IReadOnlyDictionary<string, object?>? record, string? dose = null)
    {
        if (Fields(record, dose) is not { } rest)
            return;

        treatment.KeepsUploadedRest = true;
        treatment.InsulinType ??= KeptField.String(rest, InsulinType);
        treatment.Automatic ??= KeptField.Bool(rest, Automatic);
        treatment.BolusType ??= KeptField.String(rest, Type);
        treatment.IsBasalInsulin ??= KeptField.Bool(rest, IsBasalInsulin);
        treatment.BolusCalculatorResult ??= KeptField.String(rest, BolusCalculatorResult);
        treatment.Glucose ??= KeptField.Double(rest, Glucose);
        treatment.GlucoseType ??= KeptField.String(rest, TypeOfGlucose);
        treatment.Units ??= KeptField.String(rest, Units);
        treatment.IsAnnouncement ??= KeptField.Bool(rest, IsAnnouncement);
        RestoreUnread(treatment, rest);
    }

    /// <summary>
    /// Serves on a meal, projected with the rest of its bolus, the fields only its carbs were uploaded with. The
    /// bolus speaks for every other field a treatment model reads.
    /// </summary>
    public static void RestoreCarbs(Treatment meal, CarbIntake carbs)
    {
        if (Fields(carbs.AdditionalProperties, dose: null) is { } rest)
            RestoreUnread(meal, rest);
        RestoreAnnouncement(meal, carbs.AdditionalProperties);
    }

    /// <summary>
    /// The fields of <paramref name="treatment"/> Nocturne keeps that no fingerprint of a treatment reads by name:
    /// what <see cref="Keep"/> may keep, the credentials it was sent with, and <c>boluscalc</c>, <c>programmed</c> and <c>unabsorbed</c>.
    /// </summary>
    internal static IEnumerable<KeyValuePair<string, object?>> Unread(Treatment treatment) =>
    [
        .. (UploadedCredentials.AsSent(treatment, treatment.AdditionalProperties) ?? []).Where(field => IsKeepable(field.Key)).Select(field => new KeyValuePair<string, object?>(field.Key, field.Value)),
        new(InsulinType, treatment.InsulinType),
        new(IsBasalInsulin, treatment.IsBasalInsulin),
        new(BolusCalculatorResult, treatment.BolusCalculatorResult),
        new(UploadedBolusCalc.Field, treatment.BolusCalc),
        new("programmed", treatment.Programmed),
        new("unabsorbed", treatment.Unabsorbed),
    ];

    /// <summary>What an edit of <paramref name="treatment"/> compares to tell a changed dose.</summary>
    public static (string Dose, bool? Automatic) StandingOf(Treatment treatment) =>
        (string.Join('/', Text(treatment.Insulin), Text(treatment.Absolute), Text(treatment.Rate), Text(treatment.Percent), Text(treatment.Duration)), treatment.Automatic);

    /// <summary>
    /// Takes from <paramref name="edited"/>, a stored treatment with a patch merged into it, the fields the patch
    /// left as they were and made untrue: those that restate the dose it changed, and the <c>isSMB</c> of a bolus
    /// it says is not automatic.
    /// </summary>
    /// <param name="edited">The treatment with the patch merged in.</param>
    /// <param name="before"><see cref="StandingOf"/> it before the patch.</param>
    /// <param name="named">The fields the patch names, which stay as it sent them.</param>
    public static void DropOutdated(Treatment edited, (string Dose, bool? Automatic) before, IReadOnlyCollection<string> named)
    {
        var after = StandingOf(edited);
        foreach (var (name, value) in (edited.AdditionalProperties ?? []).Where(field => !named.Contains(field.Key)).ToList())
        {
            if ((RestatesDose(name) && after.Dose != before.Dose)
                || (after.Automatic != before.Automatic && Contradicts(edited, name, value)))
                edited.AdditionalProperties!.Remove(name);
        }
    }

    /// <summary>
    /// What <see cref="Keep"/> keeps, in the metadata of the span or activation a treatment is stored as. The
    /// <c>units</c> are those of a fingerstick, unless the metadata holds them as a target's.
    /// </summary>
    public static void KeepInMetadata(IDictionary<string, object> metadata, Treatment treatment) =>
        KeptField.CopyInto(metadata, Keep(
            null, treatment, treatment.Glucose is null || metadata.ContainsKey(Units) ? [InsulinType, Units] : [InsulinType]));

    public static void RestoreFromMetadata(Treatment treatment, IDictionary<string, object>? metadata) =>
        Restore(treatment, KeptField.OfMetadata(metadata));

    private static readonly HashSet<string> ReadByTheModel = new(StringComparer.Ordinal)
    {
        InsulinType, Automatic, Type, IsBasalInsulin, BolusCalculatorResult, Glucose, TypeOfGlucose, Units, IsAnnouncement,
    };

    private static void RestoreUnread(Treatment treatment, IReadOnlyDictionary<string, object?> rest)
    {
        foreach (var (name, value) in rest)
        {
            if (ReadByTheModel.Contains(name) || Contradicts(treatment, name, value) || KeptField.Present(value) is not { } sent)
                continue;
            (treatment.AdditionalProperties ??= new()).TryAdd(name, sent);
        }
    }

    /// <summary>The fields kept, less those that restate a dose other than <paramref name="dose"/>.</summary>
    private static IReadOnlyDictionary<string, object?>? Fields(IReadOnlyDictionary<string, object?>? record, string? dose)
    {
        if (Object(KeptField.Value(record, Key)) is not { } kept || Object(KeptField.Value(kept, FieldsKey)) is not { } fields)
            return null;

        return dose is not null && KeptField.String(kept, DoseKey) == dose
            ? fields
            : fields.Where(field => !RestatesDose(field.Key)).ToDictionary(StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, object?>? Object(object? value) => value switch
    {
        IReadOnlyDictionary<string, object?> fields => fields,
        JsonElement { ValueKind: JsonValueKind.Object } json =>
            json.EnumerateObject().DistinctBy(p => p.Name).ToDictionary(p => p.Name, object? (p) => p.Value, StringComparer.Ordinal),
        _ => null,
    };

    private static object? Detached(object? value) => KeptField.Present(value) is JsonElement json ? json.Clone() : KeptField.Present(value);

    private static string? Text(double? value) => value?.ToString("R", CultureInfo.InvariantCulture);
}
