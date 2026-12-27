using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The rule for a field a person changed on a connector's record: it keeps the person's value whatever the
/// source sends for it later, and every other field follows the source.
/// </summary>
/// <remarks>
/// Who writes decides, by the audit actor. A person (<see cref="AuditContextExtensions.IsPerson"/>) marks the fields
/// they change in <see cref="IPersonEditedEntity.EditedFields"/>. A connector, or other work of the system, leaves
/// the marked fields as they are. An uploader's or an API client's write is neither: it is stored whole, and a
/// marked field it changes is no longer the person's. A marked field that a later edit leaves out keeps its value,
/// since no sync would fill it again.
/// <para>
/// A field that no form lets a person change (a key, provenance, a link to another record or to a device, the UTC
/// offset, which a client can fill in by itself) is never marked, so it follows the source. Values that only mean
/// something together are one field.
/// </para>
/// </remarks>
public static class PersonEdits
{
    private static readonly Field<BolusEntity>[] BolusFields =
    [
        Time<BolusEntity>(),
        Of<BolusEntity, double>(nameof(Bolus.Insulin), e => e.Insulin, (e, v) => e.Insulin = v),
        Of<BolusEntity, double?>(nameof(Bolus.Programmed), e => e.Programmed, (e, v) => e.Programmed = v),
        Of<BolusEntity, double?>(nameof(Bolus.Delivered), e => e.Delivered, (e, v) => e.Delivered = v),
        Of<BolusEntity, string?>(nameof(Bolus.BolusType), e => e.BolusType, (e, v) => e.BolusType = v, UnlessLeftOut),
        Of<BolusEntity, (bool Automatic, string Kind)>(
            nameof(Bolus.Kind),
            e => (e.Automatic, e.BolusKind),
            (e, v) => (e.Automatic, e.BolusKind) = v,
            (before, after) => IsAlgorithm(before) != IsAlgorithm(after)) with
        {
            Properties = [nameof(BolusEntity.Automatic), nameof(BolusEntity.BolusKind)],
        },
        Of<BolusEntity, double?>(nameof(Bolus.Duration), e => e.Duration, (e, v) => e.Duration = v),
        Of<BolusEntity, double?>(
            nameof(Bolus.ImmediateInsulin), e => e.ImmediateInsulin, (e, v) => e.ImmediateInsulin = v, UnlessLeftOut),
        Of<BolusEntity, (string? Type, string? Context)>(
            nameof(Bolus.InsulinType),
            e => (e.InsulinType, e.InsulinContextJson),
            (e, v) => (e.InsulinType, e.InsulinContextJson) = v,
            IsAnotherInsulin,
            IsAnotherInsulin) with
        {
            Properties = [nameof(BolusEntity.InsulinType), nameof(BolusEntity.InsulinContextJson)],
        },
        Of<BolusEntity, double?>(nameof(Bolus.Unabsorbed), e => e.Unabsorbed, (e, v) => e.Unabsorbed = v, UnlessLeftOut),
    ];

    private static readonly Field<CarbIntakeEntity>[] CarbIntakeFields =
    [
        Time<CarbIntakeEntity>(),
        Of<CarbIntakeEntity, double>(nameof(CarbIntake.Carbs), e => e.Carbs, (e, v) => e.Carbs = v),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.CarbTime), e => e.CarbTime, (e, v) => e.CarbTime = v),
        Of<CarbIntakeEntity, int?>(nameof(CarbIntake.AbsorptionTime), e => e.AbsorptionTime, (e, v) => e.AbsorptionTime = v),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.FatGrams), e => e.FatGrams, (e, v) => e.FatGrams = v, UnlessLeftOut),
        Of<CarbIntakeEntity, double?>(nameof(CarbIntake.ProteinGrams), e => e.ProteinGrams, (e, v) => e.ProteinGrams = v, UnlessLeftOut),
    ];

    private static readonly Field<BGCheckEntity>[] BGCheckFields =
    [
        Time<BGCheckEntity>(),
        Of<BGCheckEntity, (double Glucose, string? Units)>(
            nameof(BGCheck.Glucose),
            e => (e.Glucose, e.Units),
            (e, v) => (e.Glucose, e.Units) = v,
            (before, after) => before.Glucose != after.Glucose || IsMmol(before.Units) != IsMmol(after.Units)) with
        {
            Properties = [nameof(BGCheckEntity.Glucose), nameof(BGCheckEntity.Units)],
        },
        Of<BGCheckEntity, string?>(
            nameof(BGCheck.GlucoseType), e => e.GlucoseType, (e, v) => e.GlucoseType = v,
            (before, after) => UnlessLeftOut(before ?? nameof(GlucoseType.Finger), after)),
    ];

    private static readonly Field<DeviceEventEntity>[] DeviceEventFields =
    [
        Time<DeviceEventEntity>(),
        Of<DeviceEventEntity, string>(nameof(DeviceEvent.EventType), e => e.EventType, (e, v) => e.EventType = v),
        Of<DeviceEventEntity, string?>(nameof(DeviceEvent.Notes), e => e.Notes, (e, v) => e.Notes = v, IsAnotherText),
    ];

    private static readonly Field<NoteEntity>[] NoteFields =
    [
        Time<NoteEntity>(),
        Of<NoteEntity, string>(nameof(Note.Text), e => e.Text, (e, v) => e.Text = v),
        Of<NoteEntity, string?>(nameof(Note.EventType), e => e.EventType, (e, v) => e.EventType = v, IsAnotherText),
        Of<NoteEntity, bool>(nameof(Note.IsAnnouncement), e => e.IsAnnouncement, (e, v) => e.IsAnnouncement = v),
    ];

    /// <remarks>
    /// <see cref="TempBasal.EndTimestamp"/> stands for the length: a span whose length a person set still follows its
    /// source to another start, and one whose start they set still takes the source's length. A length is compared to
    /// the second, since a client sends it in minutes, which seldom divide into the ticks it was stored with.
    /// </remarks>
    private static readonly Field<TempBasalEntity>[] TempBasalFields =
    [
        Of<TempBasalEntity, DateTime>(
            nameof(TempBasalEntity.Timestamp),
            e => e.Timestamp,
            (e, v) => (e.Timestamp, e.EndTimestamp) = (v, e.EndTimestamp + (v - e.Timestamp)),
            IsAnotherTime),
        Of<TempBasalEntity, TimeSpan?>(
            nameof(TempBasal.EndTimestamp),
            e => e.EndTimestamp - e.Timestamp,
            (e, v) => e.EndTimestamp = e.Timestamp + v,
            (before, after) => before is { } length && after is { } other
                ? (length - other).Duration() >= TimeSpan.FromSeconds(1)
                : before != after) with
        {
            Properties = [nameof(TempBasalEntity.Timestamp), nameof(TempBasalEntity.EndTimestamp)],
        },
        Of<TempBasalEntity, (double? Rate, double? Percent, bool FromSchedule, string Origin, string? Evidence)>(
            nameof(TempBasal.Rate),
            e => (e.Rate, e.Percent, e.RateFromSchedule, e.Origin, e.OriginEvidence),
            (e, v) =>
            {
                if (e.Origin != v.Origin)
                    RestateOrigin(e, v.Origin);
                (e.Rate, e.Percent, e.RateFromSchedule, e.Origin, e.OriginEvidence) = v;
            },
            (before, after) => before.Rate != after.Rate || before.Origin != after.Origin) with
        {
            Properties =
            [
                nameof(TempBasalEntity.Rate), nameof(TempBasalEntity.Percent), nameof(TempBasalEntity.RateFromSchedule),
                nameof(TempBasalEntity.Origin), nameof(TempBasalEntity.OriginEvidence),
            ],
        },
    ];

    /// <summary>Makes the uploaded fields the row keeps agree with <paramref name="origin"/>, as the edit that set it did.</summary>
    private static void RestateOrigin(TempBasalEntity row, string origin)
    {
        var kept = MapperHelpers.DeserializeJson<Dictionary<string, object?>>(row.AdditionalPropertiesJson);
        if (Enum.TryParse<TempBasalOrigin>(origin, out var stated) && TempBasalUploadedFields.Restate(kept, stated) is var fields)
            row.AdditionalPropertiesJson = fields is { Count: > 0 } ? JsonSerializer.Serialize(fields) : null;
    }

    private static readonly Field<BasalInjectionEntity>[] BasalInjectionFields =
    [
        Time<BasalInjectionEntity>(),
        Of<BasalInjectionEntity, double>(nameof(BasalInjection.Units), e => e.Units, (e, v) => e.Units = v),
        Of<BasalInjectionEntity, string?>(
            nameof(BasalInjection.InsulinContext),
            e => e.InsulinContextJson,
            (e, v) => e.InsulinContextJson = v,
            (before, after) => IsAnotherInsulin((null, before), (null, after)),
            (before, after) => IsAnotherInsulin((null, before), (null, after))) with
        {
            Properties = [nameof(BasalInjectionEntity.InsulinContextJson)],
        },
        Of<BasalInjectionEntity, string?>(
            nameof(BasalInjection.Notes), e => e.Notes, (e, v) => e.Notes = v, IsAnotherText),
    ];

    /// <summary>
    /// Runs <paramref name="write"/>, which writes onto the stored <paramref name="row"/>, and settles the fields a
    /// person changed for <paramref name="writer"/>. A row that keeps no edits is only written.
    /// </summary>
    internal static void Write(object row, IAuditContext? writer, Action write)
    {
        switch (row)
        {
            case BolusEntity bolus: Write(bolus, BolusFields, writer, write); break;
            case CarbIntakeEntity carbIntake: Write(carbIntake, CarbIntakeFields, writer, write); break;
            case BGCheckEntity check: Write(check, BGCheckFields, writer, write); break;
            case DeviceEventEntity deviceEvent: Write(deviceEvent, DeviceEventFields, writer, write); break;
            case NoteEntity note: Write(note, NoteFields, writer, write); break;
            case TempBasalEntity tempBasal: Write(tempBasal, TempBasalFields, writer, write); break;
            case BasalInjectionEntity injection: Write(injection, BasalInjectionFields, writer, write); break;
            default: write(); break;
        }
    }

    /// <summary>
    /// <paramref name="replacement"/> as <paramref name="writer"/> would have written it onto
    /// <paramref name="stored"/>, with the edits it then holds: for a write that stores a new row in place of the
    /// one it changes.
    /// </summary>
    public static CarbIntake Onto(CarbIntake stored, CarbIntake replacement, IAuditContext? writer)
    {
        var row = CarbIntakeMapper.ToEntity(stored);
        Write(row, writer, () => CarbIntakeMapper.UpdateEntity(row, replacement));
        var written = CarbIntakeMapper.ToDomainModel(row);
        written.Id = replacement.Id;
        return written;
    }

    /// <summary>
    /// Writes onto <paramref name="kept"/> the fields a person changed on <paramref name="copy"/>, a second row of the
    /// same record, and marks them there. A field a person changed on both keeps the value of <paramref name="kept"/>
    /// when <paramref name="keptIsLater"/> says so of the properties it is stored in.
    /// </summary>
    internal static void Take(object kept, object copy, Func<IReadOnlyList<string>, bool> keptIsLater)
    {
        switch (kept, copy)
        {
            case (BolusEntity row, BolusEntity from): Take(row, from, BolusFields, keptIsLater); break;
            case (CarbIntakeEntity row, CarbIntakeEntity from): Take(row, from, CarbIntakeFields, keptIsLater); break;
            case (BGCheckEntity row, BGCheckEntity from): Take(row, from, BGCheckFields, keptIsLater); break;
            case (DeviceEventEntity row, DeviceEventEntity from): Take(row, from, DeviceEventFields, keptIsLater); break;
            case (NoteEntity row, NoteEntity from): Take(row, from, NoteFields, keptIsLater); break;
            case (TempBasalEntity row, TempBasalEntity from): Take(row, from, TempBasalFields, keptIsLater); break;
            case (BasalInjectionEntity row, BasalInjectionEntity from): Take(row, from, BasalInjectionFields, keptIsLater); break;
            default: throw new ArgumentException($"{kept.GetType().Name} and {copy.GetType().Name} keep no edits of one record.", nameof(kept));
        }
    }

    private static void Take<T>(T kept, T copy, Field<T>[] fields, Func<IReadOnlyList<string>, bool> keptIsLater)
        where T : IPersonEditedEntity
    {
        var own = kept.EditedFields ?? [];
        var edited = copy.EditedFields ?? [];
        var taken = fields.Where(f => edited.Contains(f.Name) && !(own.Contains(f.Name) && keptIsLater(f.Properties))).ToList();
        if (taken.Count == 0)
            return;

        foreach (var field in taken)
            field.Copy(copy, kept);
        kept.EditedFields = [.. own.Union(taken.Select(f => f.Name)).Order(StringComparer.Ordinal)];
    }

    private static void Write<T>(T row, Field<T>[] fields, IAuditContext? writer, Action write)
        where T : IPersonEditedEntity
    {
        var ofConnector = DataSources.IsConnector(row.DataSource);
        var edited = row.EditedFields ?? [];
        var held = fields.Select(field => (field.Name, Value: field.Hold(row))).ToList();
        write();

        string[] changed = writer.IsSystemWriter()
            ? []
            : [.. held.Where(f => writer.IsPerson() ? f.Value.Edited() : f.Value.Differs()).Select(f => f.Name)];
        foreach (var (name, value) in held)
            if (edited.Contains(name) && !changed.Contains(name))
                value.PutBack();

        if (!writer.IsPerson())
            edited = [.. edited.Except(changed)];
        else if (ofConnector)
            edited = [.. edited.Union(changed).Order(StringComparer.Ordinal)];

        if (!edited.SequenceEqual(row.EditedFields ?? []))
            row.EditedFields = edited.Length == 0 ? null : edited;
    }

    /// <summary>The time an edit replaced, read from the changes <see cref="MutationAuditInterceptor"/> records, or null when it kept the time.</summary>
    internal static DateTime? TimeReplacedBy(string changesJson) =>
        TimeReplacedBy(changesJson, nameof(V4RecordBase.Timestamp));

    /// <summary>The changes the audit log holds of people to the rows <paramref name="ids"/> of <typeparamref name="T"/>, oldest first.</summary>
    internal static async Task<List<(Guid Id, string ChangesJson)>> ChangesOfAsync<T>(
        NocturneDbContext context, Guid[] ids, CancellationToken ct) where T : class
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        return (await context.MutationAuditLog.AsNoTracking()
                .Where(a => a.EntityType == type && a.Action == "update" && a.EntityId != null && ids.Contains(a.EntityId.Value)
                    && a.ActorSubjectId != null && a.ChangesJson != null)
                .OrderBy(a => a.CreatedAt)
                .Select(a => new { Id = a.EntityId!.Value, a.ChangesJson })
                .ToListAsync(ct))
            .ConvertAll(a => (a.Id, a.ChangesJson!));
    }

    /// <summary>The text an edit replaced in <paramref name="property"/>, or null when it kept it.</summary>
    internal static string? TextReplacedBy(string changesJson, string property)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(property, out var change) && change.TryGetProperty("old", out var old)
            ? old.GetString()
            : null;
    }

    /// <summary>As <see cref="TimeReplacedBy(string)"/>, for a table that keeps its time under <paramref name="time"/>.</summary>
    internal static DateTime? TimeReplacedBy(string changesJson, string time)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(time, out var change)
               && change.TryGetProperty("old", out var old) && old.TryGetDateTime(out var at)
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
            : null;
    }

    /// <summary>
    /// Whether an audited update of a bolus or carb intake changed a field that is a person's to change. A request of
    /// theirs can write others: a pump they add is stamped on every bolus it explains.
    /// </summary>
    internal static bool ChangesAPersonsField(Type entity, string changesJson)
    {
        using var changes = JsonDocument.Parse(changesJson);
        var properties = entity == typeof(BolusEntity) ? BolusFields.SelectMany(field => field.Properties)
            : entity == typeof(CarbIntakeEntity) ? CarbIntakeFields.SelectMany(field => field.Properties)
            : throw new ArgumentException($"The fields of {entity.Name} are not read here.", nameof(entity));
        return properties.Any(name => changes.RootElement.TryGetProperty(name, out _));
    }

    /// <summary>As <see cref="TimeReplacedBy(string)"/>, for the number <paramref name="property"/> held.</summary>
    internal static double? NumberReplacedBy(string changesJson, string property)
    {
        using var changes = JsonDocument.Parse(changesJson);
        return changes.RootElement.TryGetProperty(property, out var change)
               && change.TryGetProperty("old", out var old) && old.ValueKind == JsonValueKind.Number && old.TryGetDouble(out var number)
            ? number
            : null;
    }

    /// <summary>
    /// A filter for the rows whose time a person changed, or for the others. The names are stored as one text joined
    /// by commas, which the cast reads past its value converter.
    /// </summary>
    internal static Expression<Func<T, bool>> IsMoved<T>(bool moved) where T : class =>
        row => (("," + (string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) + ",")
            .Contains("," + nameof(V4RecordBase.Timestamp) + ",")) == moved;

    /// <summary>The credentials whose write <see cref="AuditContextExtensions.IsPerson"/> can take for a person's, as the audit log keeps them.</summary>
    internal static readonly string[] PersonAuthTypes =
        [.. Enum.GetValues<AuthType>().Where(AuditContextExtensions.IsPersonCredential).Select(type => type.ToString())];

    /// <summary>Whether the marks of a row name every edit of a person it holds.</summary>
    internal static bool MarksEveryEdit(Type entity) =>
        typeof(IPersonEditedEntity).IsAssignableFrom(entity) && !typeof(IPartlyMarkedEdits).IsAssignableFrom(entity);

    /// <summary>
    /// The rows that hold a person's edit, or the others. A table that does not mark every edit
    /// (<see cref="MarksEveryEdit"/>) is read from the audit log too, and
    /// a row of it stored before <paramref name="auditedSince"/> and changed since counts as edited: the log no longer
    /// holds all that was done to it.
    /// </summary>
    internal static IQueryable<T> WhereEdited<T>(
        this IQueryable<T> rows, NocturneDbContext context, bool edited, DateTime? auditedSince)
        where T : class, IIdentified, ISystemTimestamped
    {
        if (MarksEveryEdit(typeof(T)))
            return rows.Where(row => ((string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) != null) == edited);

        var type = MutationAuditInterceptor.EntityName(typeof(T));
        var since = auditedSince ?? DateTime.MinValue.ToUniversalTime();
        var edits = context.MutationAuditLog.Where(a =>
            a.EntityType == type && a.Action == "update" && a.ActorSubjectId != null && PersonAuthTypes.Contains(a.AuthType!));
        return typeof(IPersonEditedEntity).IsAssignableFrom(typeof(T))
            ? rows.Where(row =>
                ((string?)EF.Property<object?>(row, nameof(IPersonEditedEntity.EditedFields)) != null
                    || (row.SysCreatedAt < since && row.SysUpdatedAt > row.SysCreatedAt)
                    || edits.Any(a => a.EntityId == row.Id)) == edited)
            : rows.Where(row =>
                ((row.SysCreatedAt < since && row.SysUpdatedAt > row.SysCreatedAt)
                    || edits.Any(a => a.EntityId == row.Id)) == edited);
    }

    /// <summary>
    /// The rows a person did anything to that the audit log holds, for a table whose edits replace the row, which the log
    /// keeps as a delete and not as an update.
    /// </summary>
    internal static IQueryable<T> WhereTouchedByPerson<T>(this IQueryable<T> rows, NocturneDbContext context)
        where T : class, IIdentified
    {
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        return rows.Where(row => context.MutationAuditLog.Any(a =>
            a.EntityType == type && a.EntityId == row.Id && a.ActorSubjectId != null && PersonAuthTypes.Contains(a.AuthType!)));
    }

    private static Field<T> Time<T>() where T : V4TimeSeriesEntityBase =>
        Of<T, DateTime>(
            nameof(V4RecordBase.Timestamp), e => e.Timestamp, (e, v) => e.Timestamp = v, IsAnotherTime);

    private static bool IsAnotherTime(DateTime before, DateTime after) =>
        RecordTime.AtMillisecond(before) != RecordTime.AtMillisecond(after);

    /// <summary>
    /// Whether the value changed to another one, for a field that an edit of something else can leave out, which is not
    /// the person's change.
    /// </summary>
    private static bool UnlessLeftOut<TValue>(TValue before, TValue after) =>
        after is not null && !EqualityComparer<TValue>.Default.Equals(before, after);

    private static bool IsAnotherText(string? before, string? after) => (before ?? "") != (after ?? "");

    private static bool IsAlgorithm((bool Automatic, string Kind) bolus) =>
        bolus.Automatic || bolus.Kind == nameof(BolusKind.Algorithm);

    private static bool IsMmol(string? units) => units == nameof(GlucoseUnit.Mmol);

    /// <summary>
    /// With an insulin's settings, only another insulin is a change, or a name for one that had none: not newer
    /// settings or another spelling. An edit without them says which insulin by its type alone.
    /// </summary>
    private static bool IsAnotherInsulin((string? Type, string? Context) before, (string? Type, string? Context) after)
    {
        var stored = ContextOf(before.Context);
        if (ContextOf(after.Context) is { } context)
        {
            if (context.PatientInsulinId != stored?.PatientInsulinId)
                return true;
            if (stored.NamesAnInsulin() || TreatmentInsulinContext.IsInsulinName(before.Type))
                return false;
        }

        return (before.Type ?? "") != (after.Type ?? "");
    }

    private static TreatmentInsulinContext? ContextOf(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<TreatmentInsulinContext>(json);

    private static Field<T> Of<T, TValue>(
        string name, Func<T, TValue> read, Action<T, TValue> write, Func<TValue, TValue, bool>? edited = null,
        Func<TValue, TValue, bool>? differs = null) =>
        new(name, row =>
        {
            var before = read(row);
            bool Differs() => differs?.Invoke(before, read(row)) ?? !EqualityComparer<TValue>.Default.Equals(before, read(row));
            return new HeldValue(
                edited is null ? Differs : () => edited(before, read(row)), Differs, () => write(row, before));
        }, (from, to) => write(to, read(from)));

    /// <summary>
    /// A field a person can change; <c>Hold</c> takes its value from a row before a write, and <c>Copy</c> writes the
    /// value of its first row onto its second.
    /// </summary>
    private sealed record Field<T>(string Name, Func<T, HeldValue> Hold, Action<T, T> Copy)
    {
        /// <summary>The properties of the row the field is stored in, which the audit log names.</summary>
        public IReadOnlyList<string> Properties { get; init; } = [Name];
    }

    /// <param name="Edited">Whether what the row holds now is an edit of the held value, had a person written it.</param>
    /// <param name="Differs">Whether the row holds anything else than the held value now.</param>
    /// <param name="PutBack">Writes the held value onto the row again.</param>
    private sealed record HeldValue(Func<bool> Edited, Func<bool> Differs, Action PutBack);
}
