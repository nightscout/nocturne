using System.Diagnostics.CodeAnalysis;
using Nocturne.Core.Constants;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Treatments;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Serializers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

using V4Models = Nocturne.Core.Models.V4;
using CarbIntakeEntity = Nocturne.Infrastructure.Data.Entities.V4.CarbIntakeEntity;
using NoteEntity = Nocturne.Infrastructure.Data.Entities.V4.NoteEntity;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="Treatment"/> records into v4 granular models based on
/// <see cref="Treatment.EventType"/>.
/// <list type="bullet">
///   <item><description>Bolus/Meal/Correction → <see cref="V4Models.Bolus"/></description></item>
///   <item><description>Carb Correction/Meal → <see cref="V4Models.CarbIntake"/></description></item>
///   <item><description>BG Check → <see cref="V4Models.BGCheck"/></description></item>
///   <item><description>Bolus Wizard → <see cref="V4Models.BolusCalculation"/> (+ optional <see cref="V4Models.Bolus"/>)</description></item>
///   <item><description>Note/Announcement → <see cref="V4Models.Note"/></description></item>
///   <item><description>Device events → <see cref="V4Models.DeviceEvent"/></description></item>
///   <item><description>Temp Basal → <see cref="V4Models.TempBasal"/></description></item>
///   <item><description>Combo Bolus → <see cref="V4Models.TempBasal"/> for the part given over time (<see cref="ExtendedBolusPart"/>), beside the bolus and carbs it holds</description></item>
///   <item><description>Profile Switch, AAPS effective profile switch → <see cref="V4Models.ProfileActivation"/></description></item>
///   <item><description>Override, Temporary Target → delegated to <see cref="IStateSpanService"/></description></item>
/// </list>
/// Supports idempotent create-or-update via <c>LegacyId</c> matching.
/// </summary>
/// <seealso cref="ITreatmentDecomposer"/>
/// <seealso cref="IStateSpanService"/>
internal class TreatmentDecomposer : DecomposerBase, ITreatmentDecomposer
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IDecomposedTreatmentKeys _keys;
    private readonly LegacyTreatmentRepositories _repositories;
    private readonly FoodLogCarbHolds _foodLogHolds;
    private readonly IStateSpanService _stateSpanService;
    private readonly RemovedPumpEvents _removedPumpEvents;
    private readonly IPumpSnapshotRepository _pumpSnapshots;
    private readonly ProfileActivationWriter _profileActivationWriter;
    private readonly ITreatmentFoodService _treatmentFoodService;
    private readonly IDeviceService _deviceService;
    private readonly IPatientDeviceStamper _patientDeviceStamper;
    private readonly IActiveProfileResolver _activeProfileResolver;
    private readonly IPatientInsulinRepository _insulinRepo;
    private readonly RelativeTempBasalRates _relativeTempBasalRates;
    private readonly IAuditContext _auditContext;
    private readonly ITenantAccessor _tenant;
    private readonly SkippedTreatmentMemo _skipped;
    private readonly IServiceProvider _services;
    private readonly IRecordChangePublisher? _changes;
    private readonly TimeProvider _time;

    public TreatmentDecomposer(
        INocturneDbContextFactory contexts,
        IDecomposedTreatmentKeys keys,
        LegacyTreatmentRepositories repositories,
        IStateSpanService stateSpanService,
        RemovedPumpEvents removedPumpEvents,
        IPumpSnapshotRepository pumpSnapshots,
        ProfileActivationWriter profileActivationWriter,
        ITreatmentFoodService treatmentFoodService,
        FoodLogCarbHolds foodLogHolds,
        IDeviceService deviceService,
        IPatientDeviceStamper patientDeviceStamper,
        IActiveProfileResolver activeProfileResolver,
        IPatientInsulinRepository insulinRepo,
        RelativeTempBasalRates relativeTempBasalRates,
        IAuditContext auditContext,
        ITenantAccessor tenant,
        SkippedTreatmentMemo skipped,
        IServiceProvider services,
        ILogger<TreatmentDecomposer> logger,
        TimeProvider time,
        IRecordChangePublisher? changes = null)
        : base(logger)
    {
        _time = time;
        _changes = changes;
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _keys = keys;
        _repositories = repositories;
        _stateSpanService = stateSpanService;
        _removedPumpEvents = removedPumpEvents;
        _pumpSnapshots = pumpSnapshots;
        _profileActivationWriter = profileActivationWriter;
        _treatmentFoodService = treatmentFoodService;
        _foodLogHolds = foodLogHolds;
        _deviceService = deviceService;
        _patientDeviceStamper = patientDeviceStamper;
        _activeProfileResolver = activeProfileResolver;
        _insulinRepo = insulinRepo;
        _relativeTempBasalRates = relativeTempBasalRates;
        _auditContext = auditContext;
        _tenant = tenant;
        _skipped = skipped;
        _services = services;
    }

    /// <summary>
    /// Establishes the dedup identity for a treatment. Decomposition keys create-or-update on
    /// <see cref="Treatment.Id"/> (persisted as <c>LegacyId</c>), so a treatment with no <c>Id</c>
    /// has nothing to match against and is inserted again on every re-upload, producing duplicate
    /// rows. Identity is resolved in precedence order:
    /// <list type="number">
    ///   <item><description>an explicit Nightscout <c>_id</c> (unchanged);</description></item>
    ///   <item><description>the <c>syncIdentifier</c> sent by LoopKit/NightscoutKit uploaders
    ///   (xDrip4iOS, Trio, Loop) that omit <c>_id</c>;</description></item>
    ///   <item><description>a deterministic synthetic id derived from the event's defining fields
    ///   and its client ids for fully identifier-less treatments (e.g. xDrip4iOS BG checks;
    ///   <see cref="ComputeSyntheticId"/>).</description></item>
    /// </list>
    /// The synthetic id keys on the exact event time, so re-uploads of one logical event collapse
    /// while genuinely distinct events (e.g. two boluses seconds apart, or one entry from two client
    /// records) keep separate ids and are never merged. Requires a resolved <see cref="Treatment.Mills"/>
    /// (see the Treatment timestamp fallback); without one the treatment is left unidentified rather
    /// than risk a wrong key. A lowercase <c>id</c> is deliberately not an identity; see
    /// <see cref="TreatmentClientId"/>. A row stored before client ids were hashed keeps the id of its
    /// content alone, which <see cref="SettleIdentitiesAsync"/> may give a re-send instead.
    /// </summary>
    internal static void NormalizeIdentity(Treatment treatment)
    {
        if (!string.IsNullOrEmpty(treatment.Id))
            return;

        if (!string.IsNullOrEmpty(treatment.SyncIdentifier))
        {
            treatment.Id = treatment.SyncIdentifier;
            return;
        }

        if (treatment.Mills > 0 && !string.IsNullOrEmpty(treatment.EventType))
        {
            treatment.Id = ComputeSyntheticId(treatment);
        }
    }

    /// <summary>
    /// Every id a write of <paramref name="treatment"/> may be stored under: those it names, or for one that
    /// names none those <see cref="SettleIdentitiesAsync"/> chooses from.
    /// </summary>
    internal static IEnumerable<string> IdentitiesOf(Treatment treatment)
    {
        string[] named = [.. new[] { treatment.Id, treatment.SyncIdentifier }.OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id))];
        return named.Length > 0 || treatment.Mills <= 0 || string.IsNullOrEmpty(treatment.EventType)
            ? named
            : [ComputeSyntheticId(treatment), ContentId(treatment)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="NormalizeIdentity"/>, then a read window for the rows stored before client ids were
    /// hashed, which stay under their <see cref="ContentId"/>: a treatment whose synthetic id no row
    /// holds takes its content id when a row holding that is not another client record
    /// (<see cref="TreatmentClientId.IsDifferentRecord"/>), so a re-send updates the row, or meets its
    /// user tombstone, rather than storing the event again. A write of the batch that takes a content
    /// id from a live row updates it, so for the writes after it that row holds the taker's client ids,
    /// as it would had they been sent one after the other; a tombstone keeps its own, and a write that
    /// matched only a tombstone is skipped as a user delete and changes nothing, before the batch is
    /// written as the last version per legacy id (<see cref="Writing"/>), so it is neither an earlier nor
    /// a later version of a write that updates the live row. A treatment with no client id hashes to its
    /// content id already and costs no read; the rest cost one per batch.
    /// </remarks>
    public async Task SettleIdentitiesAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct = default)
    {
        var hashedClientIds = new List<(Treatment Treatment, string ContentId)>();
        foreach (var treatment in treatments)
        {
            var named = !string.IsNullOrEmpty(treatment.Id) || !string.IsNullOrEmpty(treatment.SyncIdentifier);
            NormalizeIdentity(treatment);
            if (!named && treatment.Id is { } id && ContentId(treatment) is var contentId && contentId != id)
                hashedClientIds.Add((treatment, contentId));
        }

        if (hashedClientIds.Count == 0)
            return;

        var held = (await _keys.GetHeldClientIdsAsync(
                [.. hashedClientIds.SelectMany(t => new[] { t.Treatment.Id!, t.ContentId }).Distinct(StringComparer.Ordinal)], ct))
            .GroupBy(row => row.LegacyId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var (treatment, contentId) in hashedClientIds)
        {
            if (held.ContainsKey(treatment.Id!) || !held.TryGetValue(contentId, out var rows))
                continue;

            var clientIds = TreatmentClientId.AllOf(treatment);
            bool SameRecord(HeldClientIds row) => !TreatmentClientId.IsDifferentRecord(contentId, clientIds, row.ClientIds);
            if (!rows.Exists(SameRecord))
                continue;

            treatment.Id = contentId;
            var tookLive = false;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Live && SameRecord(rows[i]))
                {
                    rows[i] = rows[i] with { ClientIds = clientIds };
                    tookLive = true;
                }
            }

            if (!tookLive)
                _deletedByUser.AddOrUpdate(treatment, new DeletedByUser(contentId, rows.Count(SameRecord)));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The stored rows are matched, not what reads serve: a hidden copy of another source's dose, or a row before the
    /// caller's history window, is as much the treatment. A connector's row is left alone: its next sync would write
    /// its own values back. Costs a fixed number of queries whatever the batch's size.
    /// </remarks>
    public async Task<IReadOnlyDictionary<Treatment, IReadOnlyList<string?>>> SettleSyncIdentifiersAsync(
        IReadOnlyList<Treatment> treatments, bool clamped, CancellationToken ct = default)
    {
        var settled = new Dictionary<Treatment, IReadOnlyList<string?>>(ReferenceEqualityComparer.Instance);
        var unnamed = treatments.Where(NamesOnlyItsSyncIdentifier).ToList();
        if (unnamed.Count == 0)
            return settled;

        var stored = await _keys.GetStoredAtAsync(
            [.. unnamed.SelectMany(PreBolusSplit.TimesOf).Distinct().Select(RepresentableInstant.Of).OfType<DateTime>()], ct);
        var bySyncIdentifier = LegacyTreatmentTables.ProjectStored(new StoredTreatmentRecords(
                [.. stored.Records.Where(r => !V4TreatmentChanges.IsOfAConnector(r.DataSource))],
                [.. stored.Spans.Where(s => !V4TreatmentChanges.IsOfAConnector(s.Source))]))
            // A row with no legacy id is written over by its own id, which a write does not find for a row the clamp hides.
            .Where(t => !string.IsNullOrWhiteSpace(t.SyncIdentifier) && !(clamped && string.IsNullOrEmpty(t.LegacyId)))
            .ToLookup(t => t.SyncIdentifier!, StringComparer.Ordinal);
        var candidates = unnamed.Select(t => t.SyncIdentifier!).Where(bySyncIdentifier.Contains).ToHashSet(StringComparer.Ordinal);
        if (candidates.Count == 0)
            return settled;

        // What a syncIdentifier is stored under goes on being written under it, whatever its time.
        var keyed = (await _keys.GetHeldLegacyIdsAsync(candidates, ct)).Held.Select(LegacyIdCase.Stored).ToHashSet(StringComparer.Ordinal);
        foreach (var treatment in unnamed.Where(t => candidates.Contains(t.SyncIdentifier!)))
        {
            var key = LegacyIdCase.Stored(treatment.SyncIdentifier);
            if (keyed.Contains(key))
                continue;

            if (TreatmentService.SameEventAmong(treatment, [.. bySyncIdentifier[treatment.SyncIdentifier!]]) is not { } resent)
            {
                keyed.Add(key);
                continue;
            }

            settled[treatment] = TreatmentClientId.AllOf(treatment);
            TreatmentClientId.KeepStored(treatment, resent);
            treatment.Id = resent.LegacyId ?? resent.Id;
        }

        return settled;
    }

    private static bool NamesOnlyItsSyncIdentifier(Treatment treatment) =>
        string.IsNullOrWhiteSpace(treatment.Id) && !string.IsNullOrWhiteSpace(treatment.SyncIdentifier);

    /// <inheritdoc />
    public async Task SettleSplitCarbsIdsAsync(IReadOnlyList<Treatment> carbs, CancellationToken ct = default)
    {
        var meals = carbs
            .Where(c => c.PreBolusMealId is { Length: > 0 })
            .ToDictionary(c => new Treatment { Id = c.PreBolusMealId, EventType = c.EventType });
        foreach (var (meal, planned) in await PlanAsync([.. meals.Keys], ct))
        {
            if (planned.Id is not { Length: > 0 } stored || stored == meals[meal].PreBolusMealId)
                continue;

            meals[meal].PreBolusMealId = stored;
            meals[meal].Id = PreBolusSplit.CarbsId(stored);
        }

        var derived = carbs
            .Where(c => c.PreBolusMealId is { Length: > 0 })
            .Select(c => (Carbs: c, Others: PreBolusSplit.CarbsIdLookupForms(c.PreBolusMealId!).Skip(1).ToList()))
            .Where(c => c.Others.Count > 0)
            .ToList();
        if (derived.Count == 0)
            return;

        var held = (await _keys.GetHeldLegacyIdsAsync([.. derived.SelectMany(c => c.Others).Distinct(StringComparer.Ordinal)], ct)).Held;
        foreach (var (treatment, others) in derived)
        {
            if (others.FirstOrDefault(held.Contains) is { } stored)
                treatment.Id = stored;
        }
    }

    /// <summary>
    /// The treatments <see cref="SettleIdentitiesAsync"/> settled onto a content id that only user
    /// tombstones of their own record hold, and those <see cref="LeaveTheDoseOfDeletedPartsAsync"/> pointed at a part a
    /// person deleted, with the number of those tombstones.
    /// </summary>
    private readonly ConditionalWeakTable<Treatment, DeletedByUser> _deletedByUser = new();

    private sealed record DeletedByUser(string Id, int Tombstones);

    /// <summary>
    /// <see cref="Treatment.Absolute"/> as it read before it stopped reading through
    /// <see cref="Treatment.Rate"/> beside a percent, so ids and fingerprints already stored still match.
    /// </summary>
    private static double? HashedAbsolute(Treatment t) => t.Absolute ?? t.RateWithAnyInsulin;

    /// <summary>
    /// Computes a deterministic identifier for an identifier-less treatment by hashing its
    /// defining fields: event type, exact time, source, every dose and value field, and the client
    /// ids (<see cref="TreatmentClientId"/>) it carries. Only re-uploads of the same event from the
    /// same client record collapse: two client records with the same content keep two ids, as
    /// Nightscout keeps both. A treatment with no client id hashes as <see cref="ContentId"/> alone,
    /// so its id is the one it was always stored under.
    /// </summary>
    internal static string ComputeSyntheticId(Treatment t)
    {
        var content = ContentCanonical(t);
        var clientIds = TreatmentClientId.AllOf(t);
        return SyntheticIdOf(clientIds.Any(id => id is not null)
            ? string.Join("|", [content, .. clientIds])
            : content);
    }

    /// <summary>
    /// The synthetic id <paramref name="t"/> was given before client ids were hashed, which rows
    /// stored then still carry (<see cref="SettleIdentitiesAsync"/>).
    /// </summary>
    internal static string ContentId(Treatment t) => SyntheticIdOf(ContentCanonical(t));

    private static string ContentCanonical(Treatment t)
    {
        return string.Join(
            "|",
            t.EventType,
            t.Mills.ToString(CultureInfo.InvariantCulture),
            t.EnteredBy,
            Fmt(t.Insulin),
            Fmt(t.Carbs),
            Fmt(t.Glucose),
            t.GlucoseType,
            Fmt(t.DurationWithAnyInsulin),
            Fmt(HashedAbsolute(t)),
            Fmt(t.RateWithAnyInsulin),
            Fmt(t.Percent),
            t.Notes);

        static string Fmt(double? value) =>
            value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string SyntheticIdOf(string canonical)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(canonical));
        // Marker + 60 hex chars keeps the synthetic id compact (64 chars).
        return TreatmentClientId.SyntheticIdPrefix + Convert.ToHexStringLower(hash)[..60];
    }

    /// <summary>
    /// The models of <see cref="DecomposedTreatmentTables"/> a treatment decomposes into, plus the state-span
    /// sub-kind flags and the parsed device-event type, as <see cref="ClassifyTreatment"/> reads them.
    /// <c>IsEmptyDose</c> marks a dose read from Nightscout with no insulin, carbs or other nutrition to store.
    /// <c>Keeps</c> holds the models of the doses the treatment holds unread (<see cref="Treatment.UnreadDoses"/>) and of
    /// those its client is not served (<see cref="HiddenMealCarbsScope"/>) or says nothing of (<see cref="Treatment.LeavesCarbs"/>),
    /// and of those the pull leaves as they are (<see cref="SwitchedOffRecords"/>): none is written, and a stored one is not dropped.
    /// <c>LeavesOut</c> says that the treatment holds one of the last. <c>Extended</c> is the
    /// part of a Combo Bolus given over time, which the temp basal it writes is.
    /// </summary>
    internal readonly record struct TreatmentClassification(
        IReadOnlySet<Type> Tables,
        IReadOnlySet<Type> Keeps,
        bool IsOverride,
        bool IsTemporaryTarget,
        bool IsExercise,
        bool IsLoopSuspension,
        bool IsAnnouncement,
        DeviceEventType ParsedDeviceEventType,
        bool KeepsUploadedEventType,
        bool IsEmptyDose = false,
        ExtendedBolusPart? Extended = null,
        bool LeavesOut = false)
    {
        /// <summary>Whether the treatment writes a row of <typeparamref name="TRecord"/>'s table.</summary>
        public bool Writes<TRecord>() where TRecord : V4Models.IV4Record => Tables.Contains(typeof(TRecord));

        /// <summary>
        /// True when no table was selected and no span is written, i.e. the treatment carries no recognized
        /// event type and no insulin or nutrition data.
        /// </summary>
        public bool ProducesNothing => Tables.Count == 0 && !WritesSpan;

        /// <summary>True when the treatment is stored as a state span rather than in a table.</summary>
        public bool WritesSpan => IsOverride || IsTemporaryTarget || IsExercise || IsLoopSuspension;
    }

    /// <summary>
    /// Classifies which v4 records a legacy <see cref="Treatment"/> decomposes into, based on its
    /// <see cref="Treatment.EventType"/> and the insulin or nutrition data present. This mapping is shared
    /// by <see cref="DecomposeBatchAsync"/> and <see cref="CanRepublish"/> so it lives in exactly
    /// one place.
    /// </summary>
    internal TreatmentClassification ClassifyTreatment(Treatment treatment)
    {
        var eventType = treatment.EventType?.Trim();
        // An unread dose counts as one that is there, so no other part changes kind because of it.
        var unread = treatment.UnreadDoses;
        var isNote = TreatmentTypes.Is(eventType, TreatmentTypes.Note) || TreatmentTypes.Is(eventType, TreatmentTypes.Announcement);
        var hasInsulin = (treatment.Insulin is > 0 && !(isNote && treatment.InsulinIsAmount)) || unread.HasFlag(UnreadDoses.Insulin);
        var hasFatOrProtein = treatment.Fat is > 0 || treatment.Protein is > 0;
        var hasNutrition = treatment.Carbs is > 0 || hasFatOrProtein || unread.HasFlag(UnreadDoses.Carbs);
        var extended = ExtendedBolusPart.Of(treatment);
        var hasExtended = extended is not null
            || (ExtendedBolusPart.IsComboBolus(eventType) && unread.HasFlag(UnreadDoses.Rate));
        // A bolus read from Nightscout takes its insulin from `insulin` alone, so a dose with no insulin field and
        // no nutrition is empty: it stores nothing, and as an upstream edit a pull applies it removes its record
        // (Writing). Explicit zero insulin or carbs count as supplied.
        // NIGHTSCOUT-COMPAT: Nightscout serves carbs of 0 as null, and a find for carbs leaves them out. Here a record
        // of 0 g is served as 0, as it was sent.
        var keepsEmptyDose = !ReadFromNightscout || treatment.Insulin is not null || treatment.Carbs is not null
            || hasFatOrProtein || unread != UnreadDoses.None;

        HashSet<Type> writes = [];
        void Write<TRecord>(bool when = true) where TRecord : V4Models.IV4Record
        {
            if (when)
                writes.Add(typeof(TRecord));
        }

        var delegateToStateSpan = false;
        var isProfileSwitch = false;
        var isOverride = false;
        var isTemporaryTarget = false;
        var isExercise = false;
        var isLoopSuspension = false;
        var isAnnouncement = false;
        var isEmptyDose = false;
        DeviceEventType parsedDeviceEventType = default;

        if (TreatmentTypes.IsTempBasal(eventType))
        {
            Write<V4Models.TempBasal>();
            delegateToStateSpan = true;
        }
        else if (EffectiveProfileSwitch.IsAnySwitch(treatment))
        {
            Write<V4Models.ProfileActivation>();
            isProfileSwitch = true;
            delegateToStateSpan = true;
        }
        else if (string.Equals(eventType, TreatmentTypes.TemporaryOverride, StringComparison.OrdinalIgnoreCase))
        {
            isOverride = true;
            delegateToStateSpan = true;
        }
        else if (string.Equals(eventType, TreatmentTypes.TemporaryTarget, StringComparison.OrdinalIgnoreCase)
              || string.Equals(eventType, TreatmentTypes.TemporaryTargetCancel, StringComparison.OrdinalIgnoreCase))
        {
            isTemporaryTarget = true;
            delegateToStateSpan = true;
        }
        else if (eventType != null && TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(eventType, out parsedDeviceEventType))
        {
            Write<V4Models.DeviceEvent>();
        }
        else if (PreBolusSplit.IsMealEventType(eventType))
        {
            // AAPS uploads one meal as two of these, one carrying only the carbs and one only the
            // insulin (CarbsExtension.kt, BolusExtension.kt); each half decomposes into what it
            // carries, so neither gains a zero-valued twin. A record uploaded carrying neither keeps
            // both, so it still round-trips as the Meal Bolus it was sent as.
            Write<V4Models.TempBasal>(hasExtended);
            Write<V4Models.Bolus>(hasInsulin || (!hasNutrition && !hasExtended && keepsEmptyDose));
            Write<V4Models.CarbIntake>(hasNutrition || (!hasInsulin && !hasExtended && keepsEmptyDose));
            isEmptyDose = !keepsEmptyDose && !hasExtended;
        }
        else if (string.Equals(eventType, TreatmentTypes.CorrectionBolus, StringComparison.OrdinalIgnoreCase)
              || string.Equals(eventType, TreatmentTypes.Smb, StringComparison.OrdinalIgnoreCase)
              || string.Equals(eventType, TreatmentTypes.AutomaticBolus, StringComparison.OrdinalIgnoreCase)
              || string.Equals(eventType, TreatmentTypes.Bolus, StringComparison.OrdinalIgnoreCase)
              || string.Equals(eventType, TreatmentTypes.ExternalInsulin, StringComparison.OrdinalIgnoreCase))
        {
            // As with a meal half, a dose type carrying only nutrition is a carb intake, and a Carb
            // Correction carrying only insulin is a bolus, so neither drops what it was uploaded with.
            Write<V4Models.Bolus>(hasInsulin || (!hasNutrition && keepsEmptyDose));
            Write<V4Models.CarbIntake>(hasNutrition);
            isEmptyDose = !keepsEmptyDose;
        }
        else if (string.Equals(eventType, TreatmentTypes.CarbCorrection, StringComparison.OrdinalIgnoreCase))
        {
            Write<V4Models.Bolus>(hasInsulin);
            Write<V4Models.CarbIntake>(hasNutrition || !hasInsulin);
        }
        else if (string.Equals(eventType, TreatmentTypes.BgCheck, StringComparison.OrdinalIgnoreCase))
        {
            Write<V4Models.BGCheck>();
        }
        else if (string.Equals(eventType, TreatmentTypes.Announcement, StringComparison.OrdinalIgnoreCase))
        {
            Write<V4Models.Note>();
            WriteDosesOfNote();
            isAnnouncement = true;
        }
        else if (treatment.IsTrioExercise())
        {
            isOverride = true;
            delegateToStateSpan = true;
        }
        else if (string.Equals(eventType, TreatmentTypes.Exercise, StringComparison.OrdinalIgnoreCase))
        {
            isExercise = true;
            delegateToStateSpan = true;
        }
        else if (OfflineMarkers.Is(treatment) && !hasInsulin && !hasNutrition)
        {
            isLoopSuspension = true;
            delegateToStateSpan = true;
        }
        else if (string.Equals(eventType, TreatmentTypes.Note, StringComparison.OrdinalIgnoreCase))
        {
            Write<V4Models.Note>();
            WriteDosesOfNote();
        }
        else if (string.Equals(eventType, TreatmentTypes.BolusWizard, StringComparison.OrdinalIgnoreCase))
        {
            Write<V4Models.BolusCalculation>();
            // Also produce a Bolus if insulin was delivered
            Write<V4Models.Bolus>(hasInsulin);
            // Carbs alone are those the wizard was given, unless they are stored beside it without the bolus they were sent with.
            // So are they when the calculation is left out, unless it is stored already (ClassifyAsync).
            Write<V4Models.CarbIntake>(hasNutrition && (PartsApartScope.Of(treatment.Id)?.Carbs is not null
                || SwitchedOffRecords.Types.Contains(typeof(V4Models.BolusCalculation))));
        }

        // A dose with nutrition produces both records regardless of its event type.
        var statesCarbs = Writes<V4Models.BolusCalculation>() && PartsApartScope.Of(treatment.Id)?.StatesCarbs is { } stated && stated == treatment.Carbs;
        if (hasInsulin && hasNutrition && !statesCarbs)
        {
            Write<V4Models.Bolus>();
            Write<V4Models.CarbIntake>();
        }

        if (treatment.HasDoseBeside)
        {
            Write<V4Models.Bolus>(hasInsulin);
            Write<V4Models.CarbIntake>(hasNutrition);
        }

        // Fallback: for unrecognized event types, produce records based on what data is present
        if (writes.Count == 0 && !delegateToStateSpan)
        {
            Write<V4Models.Bolus>(hasInsulin);
            Write<V4Models.CarbIntake>(hasNutrition);

            if (writes.Count > 0)
            {
                Logger.LogInformation(
                    "Unrecognized event type '{EventType}', producing records based on data (insulin={HasInsulin}, nutrition={HasNutrition})",
                    treatment.EventType, hasInsulin, hasNutrition);
            }
        }

        // A bolus or carb intake beside a record served under the event type (a wizard's
        // calculation, a BG check) is served as it was before the type was kept. A note is served as part of its
        // dose, which has the type for both.
        var keepsUploadedEventType = !Writes<V4Models.BGCheck>() && !Writes<V4Models.BolusCalculation>()
            && !Writes<V4Models.DeviceEvent>() && !delegateToStateSpan;

        // Produce a Note record for any treatment with non-empty Notes, unless we're already
        // producing a Note (avoids duplicate). The served state spans and device events keep their
        // notes themselves.
        if (!Writes<V4Models.Note>() && !isProfileSwitch && !isOverride && !isTemporaryTarget && !isExercise
            && !isLoopSuspension && !Writes<V4Models.DeviceEvent>() && !string.IsNullOrWhiteSpace(treatment.Notes))
        {
            Write<V4Models.Note>();
        }

        // Nightscout announces a flagged treatment of any type, also of one no record is made of.
        if (treatment.IsAnnouncement == true && writes.Count == 0 && !delegateToStateSpan && !isEmptyDose)
            Write<V4Models.Note>();

        // Unread insulin keeps a temp basal too, and an unread rate a bolus: the document may have changed the kind of
        // the stored dose, and dropping that one would leave nothing in its place.
        HashSet<Type> keeps = [];
        // The rate of a Combo Bolus is that of its extended part alone, so insulin given at once beside it is written.
        if (unread.HasFlag(UnreadDoses.Rate) && treatment.Insulin is > 0 && ExtendedBolusPart.IsComboBolus(eventType))
            keeps.Add(typeof(V4Models.TempBasal));
        else if ((unread & (UnreadDoses.Insulin | UnreadDoses.Rate)) != UnreadDoses.None)
            keeps.UnionWith([typeof(V4Models.Bolus), typeof(V4Models.TempBasal)]);
        if (unread.HasFlag(UnreadDoses.Carbs) || treatment.LeavesCarbs
            || (!Writes<V4Models.CarbIntake>() && HiddenMealCarbsScope.HoldsKey(treatment.Id)))
            keeps.Add(typeof(V4Models.CarbIntake));

        var switchedOff = SwitchedOffRecords.Types;
        var writesSpan = isOverride || isTemporaryTarget || isExercise || isLoopSuspension;
        var leavesSpan = writesSpan && switchedOff.Contains(typeof(StateSpan));
        var leavesOut = leavesSpan || writes.Overlaps(switchedOff);
        keeps.UnionWith(switchedOff);
        writes.ExceptWith(keeps);

        return new TreatmentClassification(
            writes, keeps, isOverride && !leavesSpan, isTemporaryTarget && !leavesSpan, isExercise && !leavesSpan,
            isLoopSuspension && !leavesSpan, isAnnouncement && !switchedOff.Contains(typeof(V4Models.Note)), parsedDeviceEventType,
            keepsUploadedEventType, isEmptyDose, extended, leavesOut);

        bool Writes<TRecord>() where TRecord : V4Models.IV4Record => writes.Contains(typeof(TRecord));

        void WriteDosesOfNote()
        {
            Write<V4Models.Bolus>(hasInsulin);
            Write<V4Models.CarbIntake>(hasNutrition);
        }
    }

    /// <summary>
    /// The treatment tables, for <see cref="DecomposerBase.PlanStoredIdentitiesAsync"/>. Write-back
    /// sends a treatment under <see cref="MongoObjectId.Coerce"/> of its key, so a uuid-shaped
    /// legacy id comes back as its prefix and any other non-ObjectId one as its hash; earlier
    /// write-backs sent the record's served id, its own uuid or that uuid's prefix, whatever its
    /// legacy id. A meal's bolus and carbs share a correlation id, so an adoption carries to both. An
    /// override or temporary target is stored as a state span, and goes upstream under its key as any
    /// treatment does.
    /// </summary>
    private IReadOnlyList<KeyedTable> TreatmentTables =>
    [
        .. LegacyTreatmentTables.ByCorrelationPrecedence.Select(table => table.Records.ReadRepository(
            _repositories,
            new KeyedTableReader(TreatmentWireForms | WireFormsBeyondDefault.GetValueOrDefault(table.Model))) with
            {
                LeftOut = SwitchedOffRecords.Types.Contains(table.Model),
            }),
        Table(new StateSpanLegacyKeys(_contexts, DecomposedTreatmentKeys.TreatmentSpanCategories), TreatmentWireForms) with
        {
            LeftOut = SwitchedOffRecords.Types.Contains(typeof(StateSpan)),
        },
    ];

    private const WireForms TreatmentWireForms = WireForms.UuidPrefix | WireForms.Hashed | WireForms.KeyedOwnId;

    private static readonly IReadOnlyDictionary<Type, WireForms> WireFormsBeyondDefault =
        new Dictionary<Type, WireForms> { [typeof(V4Models.CarbIntake)] = WireForms.PreBolusCarbs };

    private sealed class KeyedTableReader(WireForms forms) : IKeyedRepositoryReader<KeyedTable>
    {
        public KeyedTable Read<TRecord>(ILegacyKeyedRepository<TRecord> repository) where TRecord : class, V4Models.IV4Record =>
            Table(repository, forms);
    }

    /// <summary>
    /// <see cref="DecomposerBase.PlanStoredIdentitiesAsync"/> across the treatment tables, telling a
    /// write-back echo from an upstream edit by <see cref="WriteBackFingerprint"/>.
    /// </summary>
    private async Task<Dictionary<Treatment, PlannedIdentity>> PlanAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var plans = await PlanStoredIdentitiesAsync(
            treatments, TreatmentTables, ct,
            sentCopy: (treatment, stored) => WriteBackFingerprint.Of(treatment) is var fingerprint
                && (WriteBackFingerprint.MayBeSent(stored, fingerprint, now)
                    || WriteBackFingerprint.MayBeSent(stored, WriteBackFingerprint.InPart(fingerprint), now)),
            sentWhole: (treatment, stored) => WriteBackFingerprint.MayBeSent(stored, WriteBackFingerprint.Of(treatment), now),
            namesSplitHalf: PreBolusSplit.NamesWriteBackCarbs,
            sentUnder: MongoObjectId.Coerce,
            isOutdated: IsOutdatedAsync);
        foreach (var (treatment, planned) in plans.Where(p => p.Value.ChangedSplitHalf))
            Logger.LogWarning(
                "Kept treatment {LegacyId} as it is: upstream changed one half of a meal write-back sent apart, which Nocturne stores as one record",
                planned.Id);

        // A write that removes nothing cannot join two live rows, and under the key the document would put both at one time.
        var twice = plans.Where(p => RemovesNothing && p.Value is { StoredTwice: not null, Echo: false }).ToList();
        if (twice.Count > 0)
        {
            await using var db = await _contexts.CreateAsync(ct);
            var live = await StoredCopies.LiveTwiceAsync(db, [.. twice.Select(p => p.Value.StoredTwice!)], ct);
            foreach (var (treatment, planned) in twice.Where(p => live.Contains(p.Value.StoredTwice!)))
                plans[treatment] = new PlannedIdentity(planned.DocumentId, Adopt: false, Echo: false) { DocumentId = planned.DocumentId };
        }

        await LeaveTheDoseOfDeletedPartsAsync(plans, ct);
        return plans;

        // With no source to ask, as in an import, nothing tells an old dose from an edit, and the stored one stays.
        async Task<bool> IsOutdatedAsync(Treatment treatment, OlderName<Treatment> name)
        {
            if (ServedRecords.CanAsk)
                return await ServedRecords.StillServedAsync(
                    new OutdatedCopy(name.Key, name.Row.Id, name.Row.At, name.Name, name.Outranks, treatment), ct);

            Logger.LogWarning(
                "Kept treatment {LegacyId} as it is: the document read is under an id an earlier write-back used, and can be older than the record",
                name.Key);
            return true;
        }
    }

    /// <summary>
    /// Points each upload of <paramref name="plans"/> that names deleted carbs, or a deleted calculation, by the id of
    /// their record at that id, when they hold the legacy id of a bolus, or a calculation that of any dose, that is still stored, or none. The client knows
    /// only that part by it, as with live ones (<see cref="PartsApartScope"/>). Under the legacy id, or one its whole group
    /// is given, the upload would drop the bolus. A part a person deleted stays deleted.
    /// </summary>
    /// <remarks>
    /// An upload with insulin replaces the bolus. Carbs that were changed into a dose leave the same rows as a meal that
    /// lost its carbs, and that dose, sent again by the id of the carbs, would count twice. A document read from
    /// Nightscout is told from an edit by what write-back sent, under the legacy id.
    /// </remarks>
    private async Task LeaveTheDoseOfDeletedPartsAsync(Dictionary<Treatment, PlannedIdentity> plans, CancellationToken ct)
    {
        if (ReadFromNightscout)
            return;

        var named = plans
            .Where(p => p.Key.Insulin is not > 0 && !p.Key.UnreadDoses.HasFlag(UnreadDoses.Insulin)
                && p.Value is { Id: not null, DocumentId: not null } && (p.Value.Adopt || p.Value.Id != p.Value.DocumentId))
            .Select(p => (Treatment: p.Key, Key: p.Value.Adopt ? null : p.Value.Id, Name: p.Value.DocumentId!))
            .ToList();
        if (named.Count == 0)
            return;

        string[] keys = [.. named.Select(n => n.Key).OfType<string>().Distinct(StringComparer.Ordinal)];
        var boluses = Live(await _repositories.Boluses.GetHeldLegacyIdsAsync(keys, ct));
        var heldCarbs = await _repositories.CarbIntakes.GetHeldLegacyIdsAsync(keys, ct);
        var doses = boluses.Union(Live(heldCarbs)).ToHashSet(StringComparer.Ordinal);
        named.RemoveAll(n => n.Key is { } key && !doses.Contains(key));
        var ranges = LegacyWireIdLookups.OwnIdRanges([.. named.Select(n => n.Name)]);
        if (ranges.Count == 0)
            return;

        await using var db = await _contexts.CreateAsync(ct);
        await LeaveAsync(db.CarbIntakes, boluses, heldCarbs.DeletedByUser);
        await LeaveAsync(db.BolusCalculations, doses, (await _repositories.BolusCalculations.GetHeldLegacyIdsAsync(keys, ct)).DeletedByUser);

        static HashSet<string> Live(HeldLegacyIds held) => held.Held.Except(held.DeletedByUser).ToHashSet(StringComparer.Ordinal);

        async Task LeaveAsync<TEntity>(IQueryable<TEntity> parts, IReadOnlySet<string> sentWith, IReadOnlySet<string> stayDeleted)
            where TEntity : class, ILegacyIdentified, ISoftDeletable, ITenantScoped
        {
            foreach (var chunk in ranges.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
            {
                var deleted = await parts.IncludingDeleted().AsNoTracking()
                    .Where(e => e.DeletedAt != null)
                    .Where(LegacyWireIdLookups.IdInAnyRange<TEntity>(chunk))
                    .Select(e => new { e.Id, e.LegacyId, ByUser = EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty) })
                    .ToListAsync(ct);
                foreach (var row in deleted)
                {
                    var id = MongoObjectId.FromGuid(row.Id);
                    var names = LegacyWireIdLookups.NamesOf(row.Id, chunk).ToHashSet(StringComparer.Ordinal);
                    foreach (var (treatment, _, name) in named.Where(n =>
                        n.Key == row.LegacyId && (n.Key is null || sentWith.Contains(n.Key)) && names.Contains(n.Name)))
                    {
                        plans[treatment] = new PlannedIdentity(id, Adopt: false, Echo: false) { DocumentId = name };
                        if (row.LegacyId is { } key ? stayDeleted.Contains(key) : row.ByUser)
                            _deletedByUser.AddOrUpdate(treatment, new DeletedByUser(id, Tombstones: 1));
                    }
                }
            }
        }
    }

    /// <summary>The planned identity of <paramref name="treatment"/> when it is an upstream edit of a record write-back sent.</summary>
    private PlannedIdentity? UpstreamEditOf(Treatment treatment) =>
        _identities.TryGetValue(treatment, out var identity) && identity.Planned.UpstreamEdit ? identity.Planned : null;

    /// <summary>
    /// Where each treatment this scope has already planned or pointed stands, so a connector sync
    /// resolves a treatment once across <see cref="SelectForRepublishAsync"/>,
    /// <see cref="ResolveStoredIdentitiesAsync"/> and the decomposition that follows.
    /// </summary>
    private readonly ConditionalWeakTable<Treatment, StoredIdentity> _identities = new();

    private sealed class StoredIdentity(PlannedIdentity planned)
    {
        public PlannedIdentity Planned { get; } = planned;
        public bool Applied { get; init; }

        /// <summary>The second record of the treatment (<see cref="DecomposerBase.PlannedIdentity.StoredTwice"/>), until it is joined.</summary>
        public SecondCopy? StoredTwice { get; set; } = planned.StoredTwice;
    }

    /// <summary>
    /// <see cref="DecomposerBase.PointAtStoredRecordsAsync"/> across the treatment tables, applying a
    /// plan <see cref="SelectForRepublishAsync"/> already made rather than making it again, and
    /// skipping the treatments already pointed.
    /// </summary>
    /// <returns>The write-back echoes, which store nothing.</returns>
    private async Task<HashSet<Treatment>> PointAtStoredTreatmentsAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        var echoes = new HashSet<Treatment>(ReferenceEqualityComparer.Instance);
        var pending = new Dictionary<Treatment, PlannedIdentity>(ReferenceEqualityComparer.Instance);
        var unplanned = new List<Treatment>();
        // The id of parts named apart would point at the legacy id they share with a dose.
        foreach (var treatment in treatments.Where(t => PartsApartScope.Of(t.Id) is null))
        {
            if (!_identities.TryGetValue(treatment, out var identity))
                unplanned.Add(treatment);
            else if (!identity.Applied)
                pending[treatment] = identity.Planned;
            else if (identity.Planned.Echo)
                echoes.Add(treatment);
        }

        foreach (var (treatment, planned) in await PlanAsync(unplanned, ct))
            pending[treatment] = planned;

        if (pending.Count == 0)
            return echoes;

        foreach (var (treatment, applied) in await ApplyStoredIdentitiesAsync(
                     pending, TreatmentTables, changed => PlanAsync(changed, ct), ct))
        {
            _identities.AddOrUpdate(treatment, new StoredIdentity(applied) { Applied = true });
            if (applied.Echo)
                echoes.Add(treatment);
        }

        await GatherCopiesAsync(pending.Keys, ct);
        await JoinCopiesAsync(pending.Keys.Where(IsKnownEcho), WriteOrigin.Live, ct);
        await PrepareCopiesAsync(pending.Keys.Where(t => !echoes.Contains(t)), ct);
        return echoes;
    }

    /// <summary>
    /// Puts the rows that <paramref name="treatments"/> stored under their own <c>_id</c> under the key each names, where
    /// nothing holds that key (<see cref="IDecomposedTreatmentKeys.GatherCopiesAsync"/>), so that the write that
    /// follows meets them. The rows that stay under the <c>_id</c> go once the treatment is written
    /// (<see cref="JoinCopiesAsync"/>).
    /// </summary>
    private Task GatherCopiesAsync(IEnumerable<Treatment> treatments, CancellationToken ct) =>
        _keys.GatherCopiesAsync(CopiesOf(treatments), ct);

    /// <inheritdoc cref="StoredCopies.PrepareAsync"/>
    private async Task PrepareCopiesAsync(IEnumerable<Treatment> treatments, CancellationToken ct)
    {
        var copies = CopiesOf(Joinable(treatments));
        if (copies.Count == 0)
            return;

        using var system = SystemAuditScope.Push(_auditContext);
        string[] keys = [.. copies.Select(c => c.Key)];
        var before = (await _repositories.DeviceEvents.GetByLegacyIdsAsync(keys, ct)).Where(V4Models.PumpSuspensionEvents.Reads).ToList();
        await using (var db = await _contexts.CreateAsync(ct))
            await StoredCopies.PrepareAsync(db, copies, _corrections, SwitchedOffRecords.Types, ct);
        if (before.Count == 0)
            return;

        // The write that follows leaves a time a person set, and with it the suspension.
        var corrected = (await _repositories.DeviceEvents.GetByLegacyIdsAsync(keys, ct)).ToDictionary(e => e.Id);
        List<RemovedPumpEvents.Moved> moved =
        [
            .. before.Where(e => corrected.TryGetValue(e.Id, out var now) && now.EventType == e.EventType && now.Timestamp != e.Timestamp)
                .Select(e => new RemovedPumpEvents.Moved(e, corrected[e.Id].Timestamp)),
        ];
        await FoldUncoveredAsync(await MovePumpEventsAsync(moved, WriteOrigin.Live, ct), WriteOrigin.Live);
    }

    /// <summary>What <see cref="PrepareCopiesAsync"/> took before the writes of this scope, for <see cref="JoinCopiesAsync"/>.</summary>
    private readonly KeptCorrections _corrections = new();

    /// <summary>
    /// Leaves one record of each of <paramref name="treatments"/> that is stored twice: the row under its key takes what
    /// a person did to the copy (<see cref="StoredCopies.MergeAsync"/>), and the copy goes. The record under the key must
    /// hold the treatment by now: it was just written, carries its fingerprint, or is what it was sent as.
    /// </summary>
    /// <remarks>
    /// A copy with no row beside it under the key goes too: the treatment no longer has that part, or a person deleted
    /// it (<see cref="GatherCopiesAsync"/>). A treatment with an unread dose is left as it is, since the copy
    /// can hold the newer amount. The delete is the system's, so it says nothing about the dose, and it is not sent
    /// upstream. Copies of the dose that other sources reported stay.
    /// </remarks>
    private async Task JoinCopiesAsync(IEnumerable<Treatment> treatments, WriteOrigin origin, CancellationToken ct)
    {
        var joining = Joinable(treatments);
        var copies = CopiesOf(joining);
        if (copies.Count == 0)
            return;

        using var system = SystemAuditScope.Push(_auditContext);
        string[] ids = [.. copies.Select(c => c.CopyId)];
        IReadOnlyDictionary<Type, IReadOnlyList<Guid>> kept;
        Removals removed;
        await using (var db = await _contexts.CreateAsync(ct))
        {
            var delete = new DecomposedDelete(
                ids, Source: null, $"stored_twice;legacy_id={string.Join(",", ids)}", DuplicateDelete.PromoteSurvivor,
                Spans: StoredTreatmentSpans(db, ids), CarbIntakes: null, ServedNotes: null)
            {
                JoinsCopies = true,
            };
            (kept, removed) = await db.ExecuteInTransactionAsync(
                async token =>
                {
                    var merged = await StoredCopies.MergeAsync(db, copies, _corrections, SwitchedOffRecords.Types, token);
                    var (_, swept) = await SweepDecomposedTablesAsync(db, delete, token);
                    await StoredCopies.SettleSpansAsync(db, _corrections, token);
                    return (merged, swept);
                },
                detachBeforeEachAttempt: _ => true, ct: ct);
        }

        removed.Activations.UnionWith(kept.GetValueOrDefault(typeof(V4Models.ProfileActivation)) ?? []);
        await SettleAfterDeleteAsync(removed, AnnounceRemovedAsync, origin, CancellationToken.None);
        await AnnounceMergedAsync(kept, origin);
        if (removed.Count > 0)
            Logger.LogInformation("Deleted {Count} records of {Treatments} treatments that were stored a second time", removed.Count, ids.Length);
        foreach (var treatment in joining)
        {
            if (_identities.TryGetValue(treatment, out var identity))
                identity.StoredTwice = null;
        }
    }

    private static List<Treatment> Joinable(IEnumerable<Treatment> treatments) =>
        RemovesNothing ? [] : [.. treatments.Where(t => t.UnreadDoses == UnreadDoses.None)];

    private bool IsKnownEcho(Treatment treatment) =>
        _identities.TryGetValue(treatment, out var identity) && identity.Planned.KnownEcho;

    /// <summary>Whether the record <paramref name="treatment"/> names is stored under that key, rather than about to take it.</summary>
    private bool HasItsKey(Treatment treatment) =>
        _identities.TryGetValue(treatment, out var identity) && !identity.Planned.Adopt;

    private List<SecondCopy> CopiesOf(IEnumerable<Treatment> treatments) =>
        [.. treatments.Select(t => _identities.TryGetValue(t, out var identity) ? identity.StoredTwice : null).OfType<SecondCopy>().Distinct()];

    /// <inheritdoc />
    public async Task<IReadOnlySet<Treatment>> ResolveStoredIdentitiesAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken ct = default)
    {
        await SettleIdentitiesAsync(treatments, ct);
        return await PointAtStoredTreatmentsAsync(treatments, ct);
    }

    #region Decomposition Methods

    /// <summary>
    /// Whether the dose was delivered by an AID algorithm rather than the user, by the conventions
    /// the uploaders use: the <c>isBasalInsulin</c> flag (legacy AAPS), <c>Correction Bolus</c> from
    /// AAPS (BolusExtension.kt:28), <c>SMB</c> from Trio / iAPS, <c>Automatic Bolus</c>, and any
    /// treatment the uploader flags <c>automatic</c> (Loop's automatic <c>Correction Bolus</c>).
    /// AAPS also marks an SMB <c>type: "SMB"</c>, and over the v1 API <c>isSMB: true</c>; only its v3
    /// client names its <c>app</c>, so those two are what mark a v1 upload's SMB. OpenAPS (oref0)
    /// marks none, and its SMBs cannot be told from the user's corrections. A bolus that says it is not
    /// <c>automatic</c> is not made so by the first two: they also stay on one that a person made manual.
    /// </summary>
    private static bool IsAlgorithmBolus(Treatment treatment) =>
        treatment.Automatic == true
        || (treatment.Automatic is null && treatment.IsBasalInsulin == true && treatment.Insulin > 0)
        || (treatment.Automatic is null && TreatmentTypes.Is(treatment.EventType, TreatmentTypes.CorrectionBolus) && IsAapsUpload(treatment))
        || TreatmentTypes.Is(treatment.EventType, TreatmentTypes.Smb)
        || TreatmentTypes.Is(treatment.EventType, TreatmentTypes.AutomaticBolus)
        || string.Equals(treatment.BolusType, TreatmentTypes.Smb, StringComparison.OrdinalIgnoreCase)
        || KeptField.Bool(KeptField.Nullable(treatment.AdditionalProperties), IsSmbKey) == true;

    /// <summary>The flag AAPS's v1 client sets on an SMB.</summary>
    private const string IsSmbKey = "isSMB";

    private static V4Models.ProfileActivation BuildProfileActivation(Treatment treatment, Guid? correlationId)
    {
        var isEffective = EffectiveProfileSwitch.Is(treatment);
        var metadata = (isEffective ? BuildEffectiveProfileMetadata(treatment) : BuildProfileMetadata(treatment)) ?? [];
        var start = treatment.Mills.ToUtcDateTime();

        var model = ProfileActivationLegacyFields.FromSpanMetadata(metadata, start);
        model.Id = Guid.CreateVersion7();
        model.LegacyId = treatment.Id;
        model.CorrelationId = correlationId;
        model.DataSource = treatment.DataSource;
        model.Device = UploadedDevice(treatment);
        model.Origin = ProfileActivationSource.OriginOf(model.App, treatment.EnteredBy, treatment.OriginalProfileName);
        if (isEffective)
            return model;

        // The metadata keeps only a duration a write sent; one set in code is still the switch's length.
        model.RequestedDurationMs ??= treatment.Duration switch
        {
            > 0 and var minutes => (long)Math.Round(minutes * 60_000),
            < 0 => ProfileActivationLegacyFields.NeverInForceMs,
            _ => null,
        };
        if (model.RequestedDurationMs is > 0 and var duration)
            model.EndTimestamp = start.AddMilliseconds(duration);
        return model;
    }

    /// <summary>The span <paramref name="treatment"/> is stored as; null when <paramref name="c"/> writes none.</summary>
    private static StateSpan? BuildSpan(Treatment treatment, TreatmentClassification c) =>
        c.IsOverride ? Mapped(() => BuildOverrideSpan(treatment))
        : c.IsTemporaryTarget ? Mapped(() => BuildTemporaryTargetSpan(treatment))
        : c.IsExercise ? Mapped(() => BuildExerciseSpan(treatment))
        : c.IsLoopSuspension ? Mapped(() => BuildLoopSuspensionSpan(treatment))
        : null;

    private static StateSpan BuildOverrideSpan(Treatment treatment) => new()
    {
        Category = StateSpanCategory.Override,
        State = OverrideState.Custom.ToString(),
        StartTimestamp = treatment.Mills.ToUtcDateTime(),
        EndTimestamp = treatment.LengthInMilliseconds > 0 || SentDuration.IsNegative(treatment) ? SentDuration.EndOf(treatment) : null,
        Source = treatment.DataSource,
        OriginalId = treatment.Id,
        Metadata = BuildOverrideMetadata(treatment)
    };

    private static StateSpan BuildExerciseSpan(Treatment treatment) => new()
    {
        Category = StateSpanCategory.Exercise,
        State = ExerciseState,
        StartTimestamp = treatment.Mills.ToUtcDateTime(),
        // With no duration it ends where it starts: an open span would run, in every later window, as
        // exercise that never stopped.
        EndTimestamp = SentDuration.EndOf(treatment),
        Source = treatment.DataSource,
        OriginalId = treatment.Id,
        Metadata = BuildExerciseMetadata(treatment)
    };

    private const string ExerciseState = "exercise";

    private static StateSpan BuildLoopSuspensionSpan(Treatment treatment) => new()
    {
        Category = StateSpanCategory.LoopSuspension,
        State = OfflineMarkers.StateOf(treatment).ToString(),
        StartTimestamp = treatment.Mills.ToUtcDateTime(),
        EndTimestamp = OfflineMarkers.EndOf(treatment),
        Source = treatment.DataSource,
        OriginalId = treatment.Id,
        Metadata = BuildLoopSuspensionMetadata(treatment)
    };

    private static StateSpan BuildTemporaryTargetSpan(Treatment treatment)
    {
        var isCancelled = treatment.LengthInMilliseconds == 0
            || TreatmentTypes.Is(treatment.EventType, TreatmentTypes.TemporaryTargetCancel);

        return new StateSpan
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = isCancelled
                ? TemporaryTargetState.Cancelled.ToString()
                : TemporaryTargetState.Active.ToString(),
            StartTimestamp = treatment.Mills.ToUtcDateTime(),
            EndTimestamp = isCancelled ? null : SentDuration.EndOf(treatment),
            Source = treatment.DataSource,
            OriginalId = treatment.Id,
            Metadata = BuildTemporaryTargetMetadata(treatment)
        };
    }

    #endregion

    #region Mapping Methods

    /// <summary>
    /// Runs one MapTo* step, so a field value it cannot read surfaces as a
    /// <see cref="TreatmentMappingException"/>, apart from the failures of the lookups and writes
    /// around it. An <see cref="ArgumentNullException"/> is a mapping bug, not the client's data,
    /// and is left as it is.
    /// </summary>
    private static T Mapped<T>(Func<T> map)
    {
        try
        {
            return map();
        }
        catch (ArgumentException ex) when (ex is not ArgumentNullException) { throw new TreatmentMappingException(ex); }
        catch (FormatException ex) { throw new TreatmentMappingException(ex); }
        catch (OverflowException ex) { throw new TreatmentMappingException(ex); }
    }

    /// <summary>
    /// A Temp Basal with no duration ends where it starts: Nightscout reads one as a cancel, which
    /// ends the temp before it and delivers nothing. One whose duration cannot be read has no end and no rate:
    /// how long it ran is unknown, and at the sent rate it would read as known delivery until the next temp. A
    /// suspend is the exception and ends where it starts.
    /// </summary>
    internal static V4Models.TempBasal MapToTempBasal(
        Treatment treatment, Guid? correlationId, V4Models.TempBasal? stored = null)
    {
        var startTimestamp = treatment.Mills.ToUtcDateTime();
        var durationMs = SentTempBasalMills(treatment);
        var (origin, evidence) = MapTempBasalOrigin(treatment, stored);
        // A suspend's rate is known, so with an open end a length nobody sent would withhold basal as known
        if (origin == V4Models.TempBasalOrigin.Suspended)
            durationMs ??= 0;
        var delivery = durationMs is { } length
            ? SentDelivery(treatment, origin, isCancel: length == 0)
            : default;

        var tempBasal = new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            LegacyId = treatment.Id,
            AdditionalProperties = TempBasalUploadedFields.Keep(
                TempBasalAutomaticFlag.Keep(
                    TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                    treatment.Automatic
                    ?? (evidence is V4Models.TempBasalOriginEvidence.Reported ? TempBasalAutomaticFlag.Of(origin) : null)),
                treatment),
            StartTimestamp = startTimestamp,
            EndTimestamp = durationMs is { } ms ? (treatment.Mills + ms).ToUtcDateTime() : null,
            UtcOffset = treatment.UtcOffset,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            CorrelationId = correlationId,
            Rate = delivery.Rate,
            ScheduledRate = delivery.ScheduledRate,
            Percent = delivery.Percent,
            Origin = origin,
            OriginEvidence = evidence,
            PumpRecordId = treatment.PumpId?.ToString(),
        };
        tempBasal.AdditionalProperties = UploadedRest.Keep(
            tempBasal.AdditionalProperties, treatment, [UploadedRest.Automatic, UploadedRest.Type],
            UploadedRest.DoseOf(tempBasal));
        return tempBasal;
    }

    /// <summary>
    /// The extended part of a Combo Bolus. Its rate gets the schedule's under it when the batch settles
    /// (<see cref="RelativeTempBasalRates"/>).
    /// </summary>
    internal static V4Models.TempBasal MapToExtendedBolus(Treatment treatment, ExtendedBolusPart extended, Guid? correlationId)
    {
        var tempBasal = new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            LegacyId = treatment.Id,
            AdditionalProperties = extended.Keep(
                UploadedPreBolus(
                    UploadedEventType(
                        TempBasalUploadedFields.Keep(
                            TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                            treatment),
                        treatment, keep: true, TreatmentTypes.ComboBolus),
                    treatment, keep: true),
                treatment),
            StartTimestamp = treatment.Mills.ToUtcDateTime(),
            EndTimestamp = (treatment.Mills + extended.DurationMs).ToUtcDateTime(),
            UtcOffset = treatment.UtcOffset,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            CorrelationId = correlationId,
            Rate = extended.Rate,
            ExtendedBolusRate = extended.Rate,
            RateFromSchedule = true,
            Origin = V4Models.TempBasalOrigin.ExtendedBolus,
            OriginEvidence = V4Models.TempBasalOriginEvidence.Reported,
            PumpRecordId = treatment.PumpId?.ToString(),
        };
        tempBasal.AdditionalProperties = UploadedRest.Keep(
            tempBasal.AdditionalProperties, treatment, [], UploadedRest.DoseOf(tempBasal));
        return tempBasal;
    }

    /// <summary>What a temp basal delivers; the default is unknown.</summary>
    private readonly record struct TempBasalDelivery(double? Rate, double? ScheduledRate, double? Percent);

    /// <summary>The length a temp basal was sent with, zero when it was sent with none; null when it cannot be read.</summary>
    private static long? SentTempBasalMills(Treatment treatment) =>
        treatment.DurationInMilliseconds is not > 0 && treatment.DurationIsUnread ? null : treatment.LengthInMilliseconds;

    /// <summary>
    /// What a temp basal was sent to deliver. With no rate and no percent it is unknown, but for a cancel or a
    /// suspend, which deliver nothing.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout draws the scheduled basal for a temp basal with a length and no absolute or
    /// percent it can read. What the pump delivered is not known, so no rate is stored and none is served.
    /// </remarks>
    private static TempBasalDelivery SentDelivery(Treatment treatment, V4Models.TempBasalOrigin origin, bool isCancel)
    {
        if (origin == V4Models.TempBasalOrigin.Suspended)
            return new(0, null, null);
        if (treatment.Absolute is null && treatment.Percent is { } percent)
            return Relative(treatment.Rate, percent);

        return treatment.Absolute is { } absolute ? new(absolute, null, null)
            : isCancel && !treatment.RateIsUnread ? new(0, null, null)
            : default;
    }

    /// <summary>A temp set by a percent; the uploaded rate is the scheduled rate the uploader saw, changed by it.</summary>
    private static TempBasalDelivery Relative(double? rate, double percent) =>
        new(rate, rate is { } sent && percent > -100 ? sent * 100 / (100 + percent) : null, percent);

    private static (V4Models.TempBasalOrigin, V4Models.TempBasalOriginEvidence) MapTempBasalOrigin(
        Treatment treatment, V4Models.TempBasal? stored)
    {
        const V4Models.TempBasalOriginEvidence reported = V4Models.TempBasalOriginEvidence.Reported;

        if (TempBasalUploadedFields.IsSuspendReason(treatment.Reason))
        {
            // A suspend reason the stored row kept comes back with every re-send and edit, so only an origin
            // an edit names against it is a statement.
            return stored is not null
                && TempBasalUploadedFields.KeptSuspendReason(stored)
                && TryEchoedOrigin(treatment, out var named, out var namedEvidence)
                && named != stored.Origin
                && IsReportedEvidence(namedEvidence)
                    ? (named, reported)
                    : (V4Models.TempBasalOrigin.Suspended, reported);
        }

        if (treatment.Automatic is { } automatic)
            return (automatic ? V4Models.TempBasalOrigin.Algorithm : V4Models.TempBasalOrigin.Manual, reported);

        // An edit echoes the stored origin back next to the field it changes. An echoed default is
        // not a statement, or the edit would lock it in.
        if (TryEchoedOrigin(treatment, out var origin, out var echoedEvidence)
            && IsReportedEvidence(echoedEvidence))
            return (origin, reported);

        if (AapsTempBasalType.OriginOf(treatment.BolusType) is { } typed)
            return (typed, reported);

        return (V4Models.TempBasalOriginProvenance.UploaderDefault(treatment.EnteredBy, UploadedAppFields.AppOf(treatment)),
            V4Models.TempBasalOriginEvidence.Uploader);
    }

    private static bool IsReportedEvidence(string? evidence) =>
        evidence is null
        || string.Equals(evidence, nameof(V4Models.TempBasalOriginEvidence.Reported), StringComparison.OrdinalIgnoreCase);

    private static bool TryEchoedOrigin(Treatment treatment, out V4Models.TempBasalOrigin origin, out string? evidence)
    {
        origin = default;
        evidence = null;
        if (treatment.AdditionalProperties is not { } props
            || !TryGetString(props, V4Models.TempBasalOriginProvenance.OriginField, out var name)
            || !EnumNames.TryParseDefined(name, out origin))
            return false;

        if (props.ContainsKey(V4Models.TempBasalOriginProvenance.EvidenceField))
        {
            if (!TryGetString(props, V4Models.TempBasalOriginProvenance.EvidenceField, out var echoed))
                return false;
            evidence = echoed;
        }

        return true;
    }

    /// <summary>
    /// What an edit echoes back of the stored row, settled for a PUT, a PATCH and a batch alike: the length and
    /// rate it sent that cannot be read, the rate the edit did not change, the scheduled rate and device it does
    /// not state, and the origin as <see cref="SettleEchoedTempBasalOrigin"/> reads it. An origin an edit reports
    /// in place of the stored one restates the kept <c>reason</c> and <c>automatic</c> flag to agree with it.
    /// </summary>
    internal static void SettleAgainstStored(V4Models.TempBasal model, Treatment treatment, V4Models.TempBasal? stored)
    {
        KeepStoredEnd(model, treatment, stored);
        KeepStoredRate(model, treatment, stored);
        RelativeTempBasalRates.ForgetEchoedRate(model, stored);
        KeepStoredScheduledRate(model, stored);
        KeepStoredDevice(model, treatment, stored);
        SettleEchoedTempBasalOrigin(model, treatment, stored);
        // As in MapToTempBasal: the open end kept from the stored row says how long the temp ran, not the suspend
        if (stored is { EndTimestamp: null, Origin: not V4Models.TempBasalOrigin.Suspended }
            && model is { EndTimestamp: null, Origin: V4Models.TempBasalOrigin.Suspended })
            model.EndTimestamp = model.StartTimestamp;
        if (model.Origin == V4Models.TempBasalOrigin.Suspended)
            (model.Rate, model.Percent) = (0, null);
        else if (stored is { Origin: V4Models.TempBasalOrigin.Suspended })
            KeepSuspendApartFromTemp(model, treatment);
        if (stored is not null
            && model.OriginEvidence is V4Models.TempBasalOriginEvidence.Reported
            && model.Origin != stored.Origin)
            model.AdditionalProperties = TempBasalUploadedFields.Restate(model.AdditionalProperties, model.Origin);
    }

    /// <summary>
    /// The open end and the zero of a stored suspend are the suspend's. An edit that makes it a temp basal gives
    /// neither a length nor a rate by echoing them: the <c>rate</c> or <c>percent</c> it states goes before the echoed
    /// zero, an open temp is known only at 0 U/h, and a zero beside a rate that cannot be read is unknown.
    /// </summary>
    private static void KeepSuspendApartFromTemp(V4Models.TempBasal model, Treatment treatment)
    {
        if (treatment.Absolute is null or 0)
        {
            var rate = treatment.Rate is 0d ? null : treatment.Rate;
            if (treatment.Percent is { } percent)
                (model.Rate, model.ScheduledRate, model.Percent) = Relative(rate ?? (percent <= -100 ? 0 : null), percent);
            else if (rate is not null)
                model.Rate = rate;
        }

        if (model.Rate is 0d ? treatment.RateIsUnread : model.EndTimestamp is null)
            (model.Rate, model.Percent) = (null, null);
    }

    /// <summary>
    /// An edit whose duration cannot be read keeps the stored length. A row with no end is served as
    /// <c>duration</c> 0, so an edit that sends no duration keeps it open, and so does one that sends that 0 back
    /// with no rate over a row whose rate is unknown too.
    /// </summary>
    private static void KeepStoredEnd(V4Models.TempBasal model, Treatment treatment, V4Models.TempBasal? stored)
    {
        if (stored is null)
            return;

        var length = SentTempBasalMills(treatment);
        var sendsRate = treatment.Absolute is not null || treatment.Percent is not null || treatment.RateIsUnread;
        var echoesOpenEnd = stored.EndTimestamp is null
            && length == 0
            && treatment.DurationInMilliseconds is null
            && (!treatment.DurationIsSent || (stored.Rate is null && !sendsRate));
        if (length is not null && !echoesOpenEnd)
            return;

        model.EndTimestamp = model.StartTimestamp + (stored.EndTimestamp - stored.StartTimestamp);

        // With the length still unknown, a sent rate would read as delivered until the next temp
        var delivery = stored is { EndTimestamp: null, Rate: null }
            ? default
            : SentDelivery(treatment, model.Origin, isCancel: stored.EndTimestamp == stored.StartTimestamp);
        (model.Rate, model.ScheduledRate, model.Percent) = (delivery.Rate, delivery.ScheduledRate, delivery.Percent);
    }

    /// <summary>
    /// An edit whose rate cannot be read keeps the stored one, unless its percent states another. The zero of a
    /// stored suspend is the suspend's, so an edit that makes the row a temp basal does not take it.
    /// </summary>
    private static void KeepStoredRate(V4Models.TempBasal model, Treatment treatment, V4Models.TempBasal? stored)
    {
        if (stored is null
            || !treatment.RateIsUnread
            || model.Rate is not null
            || stored.Origin == V4Models.TempBasalOrigin.Suspended
            || (model.Percent is { } percent && percent != stored.Percent))
            return;

        model.Percent = stored.Percent;
        // A rate taken from the schedule is taken again, at the start the edit gives
        if (stored.RateFromSchedule)
            return;

        model.Rate = stored.Rate;
        if (stored.Percent is not null)
            model.ScheduledRate = stored.ScheduledRate;
    }

    /// <summary>
    /// An absolute temp basal carries no scheduled rate, which only a percent states, so an edit that keeps
    /// the start keeps the stored one. A moved start is in force under another schedule.
    /// </summary>
    private static void KeepStoredScheduledRate(V4Models.TempBasal model, V4Models.TempBasal? stored)
    {
        if (stored is { ScheduledRate: { } scheduled }
            && model is { Percent: null, ScheduledRate: null }
            && model.StartMills == stored.StartMills)
            model.ScheduledRate = scheduled;
    }

    /// <summary>
    /// A V4 client's row serves its app as <c>enteredBy</c>, which <see cref="UploadedDevice"/> reads before the
    /// <c>device</c> beside it, so an edit that echoes both names the app. It names a device only by sending
    /// a different <c>enteredBy</c> or a <c>device</c>. An uploader's row stores the <c>enteredBy</c> it served as
    /// its device, so its re-upload is no echo.
    /// </summary>
    private static void KeepStoredDevice(V4Models.TempBasal model, Treatment treatment, V4Models.TempBasal? stored)
    {
        if (stored is not null
            && treatment.EnteredBy is { Length: > 0 } enteredBy
            && enteredBy == TempBasalUploadedFields.ServedEnteredBy(stored)
            && stored.Device != ColumnText.DeviceOrApp(enteredBy))
            model.Device = UploadedAppFields.DeviceOf(treatment) ?? stored.Device;
    }

    /// <summary>
    /// Decides whether an echoed origin beside echoed non-<see cref="V4Models.TempBasalOriginEvidence.Reported"/>
    /// evidence is an edit or the stored row read back. A different origin is the user's statement only when
    /// the evidence echoed with it is the stored row's, since that proves the body was read from this state;
    /// a stale echo is a default for the stored origin, which <see cref="V4Models.TempBasalOriginProvenance.OnUpdate"/>
    /// settles as it does a re-upload's. A rate the edit left unset is the stored one unless its percent changed.
    /// </summary>
    internal static void SettleEchoedTempBasalOrigin(V4Models.TempBasal model, Treatment treatment, V4Models.TempBasal? stored)
    {
        if (stored is null
            || model.OriginEvidence is V4Models.TempBasalOriginEvidence.Reported
            || !TryEchoedOrigin(treatment, out var echoed, out var echoedEvidence))
            return;

        var storedEvidence = V4Models.TempBasalOriginProvenance.EvidenceOf(stored);
        if (echoed != stored.Origin
            && string.Equals(echoedEvidence, storedEvidence.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            model.Origin = echoed;
            model.OriginEvidence = V4Models.TempBasalOriginEvidence.Reported;
            return;
        }

        var settled = V4Models.TempBasalOriginProvenance.OnUpdate(
            new V4Models.TempBasalOriginState(
                stored.Origin, storedEvidence, stored.ApsSnapshotId, stored.StartMills, stored.Rate),
            new V4Models.TempBasalOriginState(
                stored.Origin,
                V4Models.TempBasalOriginEvidence.Uploader,
                null,
                model.StartMills,
                model.Percent == stored.Percent ? model.Rate ?? stored.Rate : model.Rate));
        model.Origin = settled.Origin;
        model.OriginEvidence = settled.Evidence;
        model.ApsSnapshotId = settled.ApsSnapshotId;
    }

    internal static V4Models.Bolus MapToBolus(Treatment treatment, Guid? correlationId, bool keepEventType = true)
    {
        var bolus = new V4Models.Bolus
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedPreBolus(
                UploadedEventType(
                    BolusUploadedFields.Keep(
                        TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                        treatment),
                    treatment, keepEventType, TreatmentTypes.CorrectionBolus),
                treatment, keepEventType),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            Insulin = treatment.Insulin ?? 0,
            Programmed = treatment.Programmed,
            Delivered = treatment.InsulinDelivered,
            BolusType = ParseBolusType(treatment.BolusType),
            Automatic = treatment.Automatic ?? false,
            Duration = ExtendedBolusPart.Of(treatment) is null ? treatment.Duration : null,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            SyncIdentifier = treatment.SyncIdentifier,
            InsulinType = treatment.InsulinType,
            Unabsorbed = treatment.Unabsorbed,
            InsulinContext = AapsInsulin.Read(treatment),
            DeviceId = null, // Resolved by caller via IDeviceService
            PumpRecordId = treatment.PumpId?.ToString(),
        };
        bolus.AdditionalProperties = UploadedRest.Keep(
            bolus.AdditionalProperties, treatment,
            [UploadedRest.InsulinType, UploadedRest.Automatic, UploadedRest.Type, UploadedRest.IsBasalInsulin],
            UploadedRest.DoseOf(bolus));
        return bolus;
    }

    /// <summary>
    /// A bolus is served without the part given at once, and with its type only when its uploader sent one, so an edit
    /// that states no other type and no other duration keeps how the stored bolus was delivered.
    /// NIGHTSCOUT-COMPAT: Nightscout replaces the duration with the one sent. A duration of zero or none is not taken
    /// for an edit here: a client may hold a copy that was served without one, and sending that back would have insulin
    /// on board count the extended part as given at once.
    /// </summary>
    internal static void KeepStoredDelivery(V4Models.Bolus model, Treatment treatment, V4Models.Bolus? stored)
    {
        if (stored is null
            || (treatment.Duration is > 0 and var minutes && minutes != stored.Duration && minutes != ServedMinutes(stored.Duration))
            || (model.BolusType is not null && model.BolusType != stored.BolusType))
            return;

        (model.BolusType, model.Duration, model.ImmediateInsulin) = (stored.BolusType, stored.Duration, stored.ImmediateInsulin);
        if (model.Insulin == stored.Insulin)
            (model.Programmed, model.Delivered) = (model.Programmed ?? stored.Programmed, model.Delivered ?? stored.Delivered);

        static double? ServedMinutes(double? duration) => duration is { } minutes ? Math.Round(minutes) : null;
    }

    internal static V4Models.CarbIntake MapToCarbIntake(Treatment treatment, Guid? correlationId, bool keepEventType = true)
    {
        return new V4Models.CarbIntake
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedLength.KeepOfCarbs(UploadedRest.Keep(PreBolusSplit.AddMealId(
                UploadedEventType(
                    UploadedPumpFields.KeepWithPumpId(
                        UploadedAppFields.KeepAll(
                            TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                            treatment),
                        treatment),
                    treatment, keepEventType, TreatmentTypes.CarbCorrection),
                treatment), treatment, []), treatment),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            Carbs = treatment.Carbs ?? 0,
            FatGrams = treatment.Fat,
            ProteinGrams = treatment.Protein,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            SyncIdentifier = treatment.SyncIdentifier,
            CarbTime = treatment.CarbTime,
            AbsorptionTime = treatment.AbsorptionTime,
        };
    }

    private static Dictionary<string, object?>? UploadedEventType(
        Dictionary<string, object?>? record, Treatment treatment, bool keep, string servedWithout) =>
        keep ? TreatmentUploadedEventType.AddTo(record, treatment, servedWithout) : record;

    /// <remarks>A wizard's calculation keeps the preBolus itself.</remarks>
    private static Dictionary<string, object?>? UploadedPreBolus(
        Dictionary<string, object?>? record, Treatment treatment, bool keep) =>
        keep ? TreatmentUploadedPreBolus.AddTo(record, treatment) : record;

    internal static V4Models.BGCheck MapToBGCheck(Treatment treatment, Guid? correlationId)
    {
        var glucoseType = ParseGlucoseType(treatment.GlucoseType);
        return new V4Models.BGCheck
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedGlucoseUnits.AddTo(UploadedRest.Keep(
                UploadedPumpFields.KeepWithPumpId(
                    UploadedAppFields.KeepAll(
                        TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                        treatment),
                    treatment),
                treatment, UploadedRest.FieldsOfBgCheck(glucoseType)), treatment),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            Glucose = treatment.Glucose ?? 0,
            GlucoseType = glucoseType,
            Units = V4Models.GlucoseUnits.Parse(treatment.Units),
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            SyncIdentifier = treatment.SyncIdentifier,
        };
    }

    internal static V4Models.Note MapToNote(Treatment treatment, Guid? correlationId, bool isAnnouncement)
    {
        isAnnouncement |= treatment.IsAnnouncement == true;
        var fields = UploadedAppFields.KeepAll(
            TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
            treatment);
        if (treatment.HasSetDuration)
            fields = KeptField.Add(fields, StateSpanMetadataExtensions.UploadedDurationKey,
                StateSpanMetadataExtensions.UploadedDurationOf(treatment) ?? treatment.DurationOnWire);

        return new V4Models.Note
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedRest.Keep(UploadedPumpFields.KeepWithPumpId(fields, treatment), treatment, [UploadedRest.IsAnnouncement]),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            Text = treatment.Notes ?? string.Empty,
            EventType = treatment.EventType,
            IsAnnouncement = isAnnouncement,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            SyncIdentifier = treatment.SyncIdentifier,
        };
    }

    internal static V4Models.DeviceEvent MapToDeviceEvent(Treatment treatment, Guid? correlationId, DeviceEventType deviceEventType)
    {
        return new V4Models.DeviceEvent
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedRest.Keep(
                UploadedPumpFields.KeepWithPumpId(
                    UploadedAppFields.KeepAll(
                        TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                        treatment),
                    treatment),
                treatment, []),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            EventType = deviceEventType,
            Notes = treatment.Notes,
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            SyncIdentifier = treatment.SyncIdentifier,
        };
    }

    internal static V4Models.BolusCalculation MapToBolusCalculation(Treatment treatment, Guid? correlationId)
    {
        return new V4Models.BolusCalculation
        {
            LegacyId = treatment.Id,
            AdditionalProperties = UploadedEventType(UploadedRest.Keep(
                UploadedSyncIdentifier.Keep(
                    UploadedPumpFields.KeepWithPumpId(
                        UploadedAppFields.KeepAll(
                            TreatmentUploadedTimestamp.AddTo(TreatmentClientId.ToRecord(treatment), treatment),
                            treatment),
                        treatment),
                    treatment),
                treatment, []), treatment, keep: true, servedWithout: string.Empty),
            Timestamp = treatment.Mills.ToUtcDateTime(),
            BloodGlucoseInput = treatment.BloodGlucoseInput,
            BloodGlucoseInputSource = treatment.BloodGlucoseInputSource,
            CarbInput = treatment.Carbs,
            InsulinOnBoard = treatment.InsulinOnBoard,
            InsulinRecommendation = V4Models.BolusCalculation.WholeRecommendation(
                treatment.InsulinRecommendationForCarbs, treatment.InsulinRecommendationForCorrection),
            InsulinRecommendationForCorrection = treatment.InsulinRecommendationForCorrection,
            CarbRatio = treatment.CR,
            CalculationType = MapCalculationType(treatment.CalculationType),
            Device = UploadedDevice(treatment),
            App = UploadedAppFields.AppOf(treatment),
            DataSource = treatment.DataSource,
            UtcOffset = treatment.UtcOffset,
            CorrelationId = correlationId,
            InsulinRecommendationForCarbs = treatment.InsulinRecommendationForCarbs,
            InsulinProgrammed = treatment.InsulinProgrammed,
            EnteredInsulin = treatment.EnteredInsulin,
            SplitNow = treatment.SplitNow,
            SplitExt = treatment.SplitExt,
            PreBolus = treatment.PreBolus,
        };
    }

    #endregion

    #region Parse Helpers

    internal static V4Models.BolusType? ParseBolusType(string? bolusType)
    {
        if (string.IsNullOrEmpty(bolusType))
            return null;

        return bolusType.ToLowerInvariant() switch
        {
            "normal" => V4Models.BolusType.Normal,
            "square" => V4Models.BolusType.Square,
            "dual" => V4Models.BolusType.Dual,
            _ => EnumNames.TryParseDefined<V4Models.BolusType>(bolusType, out var parsed) ? parsed : null
        };
    }

    internal static V4Models.GlucoseType? ParseGlucoseType(string? glucoseType)
    {
        if (string.IsNullOrEmpty(glucoseType))
            return null;

        return glucoseType.ToLowerInvariant() switch
        {
            "finger" => V4Models.GlucoseType.Finger,
            "sensor" => V4Models.GlucoseType.Sensor,
            _ => EnumNames.TryParseDefined<V4Models.GlucoseType>(glucoseType, out var parsed) ? parsed : null
        };
    }

    internal static V4Models.CalculationType? MapCalculationType(CalculationType? calculationType)
    {
        if (calculationType is null)
            return null;

        return calculationType.Value switch
        {
            CalculationType.Suggested => V4Models.CalculationType.Suggested,
            CalculationType.Manual => V4Models.CalculationType.Manual,
            CalculationType.Automatic => V4Models.CalculationType.Automatic,
            _ => null
        };
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Returns true if the treatment was uploaded by AAPS (AndroidAPS).
    /// AAPS sets "app": "AAPS" on all treatment uploads (NSAndroidClientImpl.kt:296).
    /// </summary>
    internal static bool IsAapsUpload(Treatment treatment) =>
        string.Equals(UploadedAppFields.AppOf(treatment), "AAPS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The device a record names: its uploader, else the <c>device</c> the upload sent. The uploader
    /// comes first because it is the key a temp basal is matched to its loop's snapshots by.
    /// </summary>
    private static string? UploadedDevice(Treatment treatment) =>
        treatment.EnteredBy ?? UploadedAppFields.DeviceOf(treatment);


    /// <summary>
    /// Removes what an earlier upload of each treatment wrote under its id that its classification
    /// now leaves out: a Note that became an effective profile switch, the carb half of a meal edited
    /// to insulin alone, the span of a switch re-sent as a note. Only the tables the treatment no
    /// longer writes lose rows, so a re-upload of the same kind removes nothing, and every record a
    /// treatment writes beside another (a wizard's bolus, a meal's two halves, a note) is kept.
    /// </summary>
    /// <remarks>
    /// It runs once a treatment's records are stored and only for one none of whose records was refused
    /// (<see cref="WriteBatchAsync"/>), so a refused re-type keeps what it held. Until the drop commits, the old
    /// and the new rows are both live, and a drop that fails leaves both: a re-send reads the old rows as still
    /// held and drops them.
    /// The removal is system-attributed: a user tombstone would stop a later upload that writes the
    /// table again from re-creating the row (<see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>).
    /// Meal carbs keyed apart are the exception, removed as the batch's own writer: their connector re-syncs them
    /// by their own id, and must not bring back carbs a person took out of the meal. So are those with no legacy
    /// id, by row id. Either kind stays when it is in doubt that the meal lost them
    /// (<see cref="SparingMealCarbsInDoubtAsync"/>).
    /// A treatment Nocturne does not store gets here only as an upstream edit (<see cref="Writing"/>), and
    /// removes every row of its record. A bolus or carbs under a temp basal's id is refused before it gets
    /// here (<see cref="Writing"/>), so one that does replaced the temp basal. An upstream edit's removal
    /// keeps the other sources' copies of each row, as the pull's delete of a record gone upstream does
    /// (<see cref="DuplicateDelete.PromoteSurvivor"/>): the edit changed Nightscout's copy of the record,
    /// not what another source reported. It names no source, since the record an upstream edit applies to
    /// is stored under its owner's (<see cref="DecomposerBase.PlannedIdentity.Owner"/>).
    /// A history-clamped writer leaves what it would leave unclamped, but for meal carbs in doubt, so its drop and
    /// the settle after it run in a scope that reads as no one (<see cref="TenantJobScope"/>): the rows the clamp
    /// hides, the copies of their duplicate groups and the neighbours a dropped activation ended. Nothing read there
    /// comes back but the writer's own legacy ids and the ids of the rows that went, which are announced as the writer
    /// reads them (<see cref="AnnounceRemovedAsync"/>).
    /// </remarks>
    /// <returns>The legacy ids that lost rows, whose treatments changed though the rows they keep may not have.</returns>
    private async Task<HashSet<string>> DropAbsentAsync(Drop drop, bool clamped, WriteOrigin origin, CancellationToken ct)
    {
        if (!drop.TakesAny)
            return [];
        var writer = new AuditContext();
        writer.CopyFrom(_auditContext);
        if (!clamped)
            return await DropAsync(drop, writer, AnnounceRemovedAsync, origin, ct);

        await using var job = TenantJobScope.Open(
            _services, _services.GetRequiredService<ITenantAccessor>().Context, ReclassifiedActor);
        using var clampedWrite = ClampedWriteScope.Open();
        return await ActivatorUtilities.CreateInstance<TreatmentDecomposer>(job.ServiceProvider).DropAsync(
            drop, writer, AnnounceRemovedAsync, origin, ct);
    }

    /// <summary>
    /// What <paramref name="written"/> leaves behind (<see cref="DropAbsentAsync"/>). The treatments of
    /// <paramref name="keepingCarbs"/> keep the carbs they hold: the half that was to take them over
    /// (<see cref="PreBolusSplit"/>) was refused. A write that <see cref="DecomposerBase.RemovesNothing"/> leaves
    /// nothing behind: every delete of the batch, by a drop or by a record that takes a row over
    /// (<see cref="TakenOverRows"/>), is of rows named here.
    /// </summary>
    private Drop DropOf(
        IEnumerable<BatchTreatment> written, StoredRows stored, BatchModels models, IReadOnlySet<string> keepingCarbs) =>
        AbsentFrom(RemovesNothing ? [] : written, stored, models, keepingCarbs);

    /// <summary>
    /// The stored parts <paramref name="written"/> no longer writes, but the carbs of the treatments of
    /// <paramref name="keepingCarbs"/>, whether or not the write removes them (<see cref="DropOf"/>).
    /// </summary>
    private Drop AbsentFrom(
        IEnumerable<BatchTreatment> written, StoredRows stored, BatchModels models, IReadOnlySet<string> keepingCarbs)
    {
        var kinds = stored.Kinds();
        var drop = new Drop([], [], SpansRead: !stored.Clamped, []);
        foreach (var batched in written)
        {
            var (_, treatment, c, _) = batched;
            if (string.IsNullOrEmpty(treatment.Id))
                continue;

            var id = treatment.Id;
            if (batched.Edits)
                drop.Edited.Add(id);
            if (UpstreamEditOf(treatment) is not null)
                drop.Causes[id] = c.ProducesNothing && c.Keeps.Count == 0 ? DropCause.UpstreamEmptied : DropCause.UpstreamEdit;
            var held = kinds.GetValueOrDefault(id) ?? [];
            foreach (var table in held.Except(c.Tables).Except(c.Keeps))
            {
                if (table == typeof(V4Models.CarbIntake) && keepingCarbs.Contains(id))
                    continue;
                if (table == typeof(V4Models.BolusCalculation) && KeepsPumpCalculation(id, c, stored))
                    continue;

                if (!drop.Tables.TryGetValue(table, out var dropIds))
                    drop.Tables[table] = dropIds = [];
                dropIds.Add(id);
                if (table == typeof(V4Models.ProfileActivation)
                    && StoredUnder(stored.Of<V4Models.ProfileActivation>(), id) is { } activation)
                    drop.Activations.Add(activation.Id);
            }

            if (!c.WritesSpan && !c.Keeps.Contains(typeof(StateSpan)) && (stored.Clamped || stored.SpanKeys.ContainsKey(id)))
                drop.Spans.Add(id);
            if (models.AbsentMealCarbs.TryGetValue(id, out var carbs) && !keepingCarbs.Contains(id))
                drop.MealCarbs[id] = carbs;
            if (models.AbsentUnkeyedMealCarbs.TryGetValue(id, out var unkeyed) && !keepingCarbs.Contains(id))
                drop.UnkeyedMealCarbs[id] = unkeyed;
        }

        return drop;
    }

    /// <summary>
    /// Whether the calculation stored under <paramref name="id"/> stays with the dose the treatment writes: a pump
    /// connector's is served with that dose under the dose's own type (<see cref="StoredGroupRow.IsUploadedCalculation"/>),
    /// so the document of a client that edits the dose is not one that took the calculation out. A wizard sent as another
    /// type is.
    /// </summary>
    private static bool KeepsPumpCalculation(string id, TreatmentClassification classification, StoredRows stored) =>
        (classification.Tables.Overlaps(DoseModels) || classification.Keeps.Overlaps(DoseModels))
        && stored.Group.Any(r => r.LegacyId == id && r.Model == typeof(V4Models.BolusCalculation) && !r.IsUploadedCalculation);

    private static readonly Type[] DoseModels = [typeof(V4Models.Bolus), typeof(V4Models.CarbIntake)];

    /// <summary>
    /// The rows of <paramref name="model"/>'s table that no delete the batch makes takes
    /// (<see cref="AuditedBulkDeleteExtensions.SparingAsync{T}"/>): those it has stored so far, the copies its source
    /// still holds (<see cref="AskForCopiesAsync"/>), and those stored before it, under its treatments' ids, as their
    /// meal carbs or as records of what the pull still serves (<see cref="LoadServedAsync"/>), whose legacy id is not
    /// in <paramref name="deleting"/>. Such a row may be of a treatment that is refused, now or in a later table.
    /// </summary>
    /// <param name="model">The model of the table.</param>
    /// <param name="deleting">The legacy ids whose rows go.</param>
    /// <param name="losingUnkeyed">The meals whose carbs with no legacy id go, by legacy id.</param>
    /// <param name="stored">The rows stored before the batch.</param>
    /// <param name="result">What the batch has stored so far.</param>
    private static Guid[] KeptRows(
        Type model, IReadOnlySet<string> deleting, IReadOnlyCollection<string> losingUnkeyed, StoredRows stored,
        TreatmentDecomposition result)
    {
        IReadOnlyList<V4Models.IV4Record> before =
            [.. stored.Records.GetValueOrDefault(model) ?? [], .. stored.Served.GetValueOrDefault(model) ?? []];
        if (model == typeof(V4Models.CarbIntake))
        {
            before =
            [
                .. before,
                .. stored.MealCarbs
                    .Where(m => !string.IsNullOrEmpty(m.Value.LegacyId) || !losingUnkeyed.Contains(m.Key))
                    .Select(m => m.Value),
            ];
        }
        return
        [
            .. result.StoredRecords.OfType<V4Models.IV4Record>().Where(r => r.GetType() == model)
                .Concat(before.Where(r => !deleting.Contains(LegacyIdCase.Stored(r.LegacyId)!)))
                .Select(r => r.Id).Concat(stored.ServedCopies.GetValueOrDefault(model) ?? []).Distinct(),
        ];
    }

    /// <summary>The meals whose split-off carbs (<see cref="Treatment.PreBolusMealId"/>) are refused so far, by legacy id.</summary>
    private static HashSet<string> KeepingCarbs(
        IReadOnlyDictionary<int, Treatment> treatments, TreatmentDecomposition result) =>
        treatments
            .Where(t => result.Rejected.ContainsKey(t.Key))
            .Select(t => LegacyIdCase.Stored(t.Value.PreBolusMealId))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>As <see cref="KeptRows"/>, for the treatment spans, by the legacy ids they are stored under.</summary>
    private static string[] KeptSpans(Drop drop, StoredRows stored, TreatmentDecomposition result) =>
    [
        .. result.StoredRecords.OfType<StateSpan>().Select(s => s.OriginalId).Concat(stored.SpanKeys.Keys)
            .Select(LegacyIdCase.Stored).OfType<string>().Concat(stored.ServedSpans).Except(drop.Spans),
    ];

    /// <summary>
    /// The rows of a <see cref="Drop"/> that a record of another treatment of the batch takes over in the same
    /// table: the carbs of a meal whose split-off half the record is (<see cref="Treatment.PreBolusMealId"/>), or
    /// a row holding the record's sync key. Left live, such a row is what the record's upsert would match, and the
    /// drop would then delete the record with it. So the record's own write drops it, in one transaction
    /// (<see cref="IBulkUpsertRepository{TRecord}.BulkUpsertReplacingAsync"/>).
    /// </summary>
    private sealed class TakenOverRows(
        Drop drop, StoredRows stored, TreatmentDecomposition result,
        Func<V4Models.IV4Record, int?> treatmentOf, IReadOnlyDictionary<int, Treatment> treatments)
    {
        public IReadOnlyList<ReplacedRecords> By<TRecord>(IReadOnlyList<TRecord> records) where TRecord : V4Models.IV4Record
        {
            var isCarbs = typeof(TRecord) == typeof(V4Models.CarbIntake);
            HashSet<string> dropped = [.. drop.Tables.GetValueOrDefault(typeof(TRecord)) ?? []];
            var mealOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var held = stored.Group
                .Where(r => r.Model == typeof(TRecord) && dropped.Contains(r.LegacyId))
                .Select(r => (Key: (r.DataSource, r.SyncIdentifier), r.LegacyId))
                .ToList();
            if (isCarbs)
            {
                foreach (var (meal, carbs) in drop.MealCarbs)
                    mealOf.TryAdd(carbs.LegacyId!, meal);
                dropped.UnionWith(mealOf.Keys);
                held.AddRange(drop.MealCarbs.Values.Select(c => (KeyHeldBy(c), c.LegacyId!)));
            }
            if (dropped.Count == 0)
                return [];

            var byKey = held
                .Where(r => !string.IsNullOrEmpty(r.Key.DataSource) && !string.IsNullOrEmpty(r.Key.SyncIdentifier))
                .ToLookup(r => r.Key, r => r.LegacyId);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var takenByKey = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                takenByKey.UnionWith(byKey[KeyHeldBy(record)].Where(id => id != record.LegacyId));
                if (!isCarbs || treatmentOf(record) is not { } index
                    || LegacyIdCase.Stored(treatments[index].PreBolusMealId) is not { Length: > 0 } meal)
                    continue;

                if (meal != record.LegacyId && dropped.Contains(meal))
                    taken.Add(meal);
                if (drop.MealCarbs.TryGetValue(meal, out var carbs) && carbs.LegacyId != record.LegacyId)
                    taken.Add(carbs.LegacyId!);
            }

            // A user tombstone holds its sync key too, and would refuse the record that takes the key over.
            HashSet<string> asWriter = isCarbs
                ? [.. drop.MealCarbs.Values.Select(c => c.LegacyId!).Except(takenByKey)]
                : [];
            taken.UnionWith(takenByKey);
            if (taken.Count == 0)
                return [];

            var kept = KeptRows(typeof(TRecord), taken, losingUnkeyed: [], stored, result);
            return [.. taken.GroupBy(id => (Cause: drop.CauseOf(mealOf.GetValueOrDefault(id, id)), AsWriter: asWriter.Contains(id))).Select(rows => new ReplacedRecords(
                [.. rows], AuditReason(rows.Key.Cause), WithCopies: DuplicatesOf(rows.Key.Cause) == DuplicateDelete.EveryCopy,
                rows.Key.AsWriter, kept))];
        }
    }

    /// <summary>
    /// Gives each row a write that <see cref="DecomposerBase.RemovesNothing"/> left under a re-typed treatment, and
    /// that another record of the import was written onto by its sync key, that record's own legacy id
    /// (<see cref="IDecomposedTreatmentKeys.HandOverAsync"/>). Kept under the re-typed treatment's, the record
    /// would go with that treatment's absent parts at the next pull of it (<see cref="DropAbsentAsync"/>). A write
    /// that removes rows needs none of this: the record's own write drops such a row first (<see cref="TakenOverRows"/>).
    /// </summary>
    /// <remarks>
    /// It runs once the batch is stored, since a row leaves the re-typed treatment's id only when another row of that
    /// treatment holds it. The re-typed treatment and the other record can be on two pages, in either order, so what
    /// this one says of either is noted (<see cref="ImportedRows"/>). A part can be left out without a refusal:
    /// another record of the import holds its sync key, or the user deleted it. Until then, and when it does not run,
    /// the row stays under the re-typed treatment's id. Meal carbs keyed apart from their bolus are never under that
    /// id, so they are not handed over.
    /// </remarks>
    /// <returns>The table and the former legacy id of each row handed over.</returns>
    private async Task<IReadOnlySet<(Type Model, string LegacyId)>> HandOverTakenRowsAsync(
        StoredRows stored, BatchModels models, TreatmentDecomposition result, CancellationToken ct)
    {
        var handedOver = new HashSet<(Type Model, string LegacyId)>();
        if (RowsOfImport is not { } rows)
            return handedOver;

        var accepted = models.Classified.Where(t => !result.Rejected.ContainsKey(t.Index)).ToList();
        foreach (var refused in models.Classified.Except(accepted).Select(t => t.Treatment.Id).OfType<string>())
        {
            foreach (var table in DecomposedTreatmentTables.All)
                rows.NoteRetyped(table.Model, refused, retyped: false);
        }
        var touched = NoteRetyped(accepted, stored, models);

        // The written row still answers with the legacy id it was stored under; its group is its new record's.
        var byGroup = accepted.Where(w => w.Treatment.Id is not null).ToLookup(w => w.CorrelationId, w => w.Treatment.Id!);
        var own = accepted.Where(w => w.Treatment.Id is not null)
            .ToDictionary(w => w.Treatment.Id!, w => w.Classification.Tables, StringComparer.Ordinal);
        var written = new Dictionary<Guid, V4Models.IV4Record>();
        foreach (var record in result.StoredRecords.OfType<V4Models.IV4Record>())
        {
            if (record is not { LegacyId: { } id, CorrelationId: { } group })
                continue;

            var owner = !(own.TryGetValue(id, out var tables) && tables.Contains(record.GetType()))
                && byGroup[group].Where(o => o != id).Distinct().ToList() is [var other] ? other : null;
            rows.NoteWritten(record.GetType(), id, record.Id, owner);
            if (owner is not null)
            {
                written[record.Id] = record;
                touched.Add((record.GetType(), id));
            }
        }

        var due = touched.Select(row => rows.HandoverOf(row.Model, row.LegacyId)).OfType<LegacyIdHandover>().ToList();
        if (due.Count == 0)
            return handedOver;

        var moved = await _keys.HandOverAsync(due, ct);
        foreach (var handover in due.Where(h => moved.Contains(h.RowId)))
        {
            rows.Forget(handover);
            if (written.TryGetValue(handover.RowId, out var record))
                record.LegacyId = handover.To;
            handedOver.Add((handover.Model, handover.From));
        }

        if (handedOver.Count > 0)
            await ReportWrittenAsync([.. handedOver.Select(h => h.Model).Distinct()]);
        return handedOver;
    }

    /// <summary>
    /// Notes for an import which parts <paramref name="treatments"/> no longer write (<see cref="ImportedRows"/>). Noted
    /// before the batch is stored, so that the upsert does not rank another document behind such a part, and again after
    /// it, when it is known which treatments were refused.
    /// </summary>
    /// <returns>The table and the legacy id of each such part.</returns>
    private HashSet<(Type Model, string LegacyId)> NoteRetyped(
        IReadOnlyCollection<BatchTreatment> treatments, StoredRows stored, BatchModels models)
    {
        var noted = new HashSet<(Type Model, string LegacyId)>();
        if (RowsOfImport is not { } rows)
            return noted;

        var absent = AbsentFrom(treatments, stored, models, new HashSet<string>());
        // Another record reaches a row by its sync key, or as the carbs of its meal. The rest would only fill the checkpoint.
        var keyed = stored.Group.Where(r => !string.IsNullOrEmpty(r.SyncIdentifier)).Select(r => (r.Model, r.LegacyId)).ToHashSet();
        foreach (var id in treatments.Select(t => t.Treatment.Id).OfType<string>())
        {
            foreach (var table in DecomposedTreatmentTables.All)
            {
                var retyped = absent.Tables.TryGetValue(table.Model, out var ids) && ids.Contains(id)
                    && (table.Model == typeof(V4Models.CarbIntake) || keyed.Contains((table.Model, id)));
                rows.NoteRetyped(table.Model, id, retyped);
                if (retyped)
                    noted.Add((table.Model, id));
            }
        }

        return noted;
    }

    /// <summary>
    /// The rows stored under the ids of <paramref name="treatments"/> that an earlier page of the import wrote with
    /// another record (<see cref="ImportedRows"/>), in tables these no longer write. Such a row has the other
    /// record's group and sync key, which the re-typed treatment's new parts must not take: a note of the other
    /// record holds that key too, and would be overwritten.
    /// </summary>
    private static HashSet<(Type Model, string LegacyId)> HeldForAnotherRecord(
        IReadOnlyList<Treatment> treatments, IReadOnlyList<TreatmentClassification> classifications)
    {
        if (RowsOfImport is not { } rows)
            return [];

        var held = new HashSet<(Type Model, string LegacyId)>();
        var written = new HashSet<(Type Model, string LegacyId)>();
        foreach (var (treatment, classification) in treatments.Zip(classifications))
        {
            if (treatment.Id is not { } id)
                continue;

            written.UnionWith(classification.Tables.Concat(classification.Keeps).Select(table => (table, id)));
            held.UnionWith(DecomposedTreatmentTables.All
                .Where(table => rows.HoldsAnother(table.Model, id)).Select(table => (table.Model, id)));
        }

        held.ExceptWith(written);
        return held;
    }

    /// <summary>
    /// The legacy ids that hold a part <see cref="DropAbsentAsync"/> would remove, which a write that
    /// <see cref="DecomposerBase.RemovesNothing"/> leaves stored. The parts of <paramref name="handedOver"/> are
    /// no longer theirs (<see cref="HandOverTakenRowsAsync"/>).
    /// </summary>
    private static HashSet<string> KeepsAbsent(
        BatchModels models, StoredRows stored, IReadOnlySet<(Type Model, string LegacyId)> handedOver)
    {
        var kinds = stored.Kinds();
        return
        [
            .. models.Classified
                .Where(w => w.Treatment.Id is { } id
                    && ((kinds.GetValueOrDefault(id) ?? []).Except(w.Classification.Tables).Any(t => !handedOver.Contains((t, id)))
                        || (!w.Classification.WritesSpan && stored.SpanKeys.ContainsKey(id))))
                .Select(w => w.Treatment.Id!),
            .. models.AbsentMealCarbs.Keys,
            .. models.AbsentUnkeyedMealCarbs.Keys,
        ];
    }

    /// <summary>The audit actor of a history-clamped writer's drop (<see cref="DropAbsentAsync"/>).</summary>
    private const string ReclassifiedActor = "treatment-reclassified";

    /// <summary>The audit actor of the settle after a history-clamped writer's change of a pump record (<see cref="SettleAsNoOneAsync{T}"/>).</summary>
    private const string SuspensionsSettledActor = "pump-suspensions-settled";

    /// <summary>
    /// What <see cref="DropAbsentAsync"/> removes: per table the legacy ids whose rows go, the legacy ids
    /// whose treatment spans go (only candidates until <c>SpansRead</c>), and the meal carbs keyed apart from
    /// their bolus, by the bolus's legacy id.
    /// </summary>
    private sealed record Drop(
        Dictionary<Type, List<string>> Tables, List<string> Spans, bool SpansRead,
        Dictionary<string, V4Models.CarbIntake> MealCarbs)
    {
        /// <summary>The meal carbs with no legacy id that go, by the bolus's legacy id.</summary>
        public Dictionary<string, V4Models.CarbIntake> UnkeyedMealCarbs { get; } = new(StringComparer.Ordinal);

        /// <summary>The legacy ids of the treatments written as an edit, whose carbs with no legacy id are not in doubt.</summary>
        public HashSet<string> Edited { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The insulin each of the batch's boluses held before it, by legacy id, or null when the caller's history
        /// clamp hides the bolus.
        /// </summary>
        public IReadOnlyDictionary<string, double?> StoredDoses { get; init; } = new Dictionary<string, double?>();

        /// <summary>Whether any row goes.</summary>
        public bool TakesAny => Tables.Count > 0 || Spans.Count > 0 || TakesCarbs;

        /// <summary>Whether any carb intake goes.</summary>
        public bool TakesCarbs =>
            Tables.ContainsKey(typeof(V4Models.CarbIntake)) || MealCarbs.Count > 0 || UnkeyedMealCarbs.Count > 0;

        /// <summary>The <see cref="TreatmentDecomposer.KeptRows"/> of each table the drop deletes from.</summary>
        public IReadOnlyDictionary<Type, Guid[]> KeptRows { get; init; } = new Dictionary<Type, Guid[]>();

        /// <inheritdoc cref="TreatmentDecomposer.KeptSpans"/>
        public string[] KeptSpans { get; init; } = [];

        /// <summary>
        /// The cause of each legacy id's removal that is not a reclassification, keyed by a treatment's id, which
        /// is held under <see cref="LegacyIdCase.Stored"/>. A lookup takes that form too, since the spans a clamped
        /// writer drops are named as the store holds them.
        /// </summary>
        public Dictionary<string, DropCause> Causes { get; } = [];

        /// <summary>
        /// The profile activations among the rows, whose neighbours are settled again even when another
        /// record's write already dropped the row (<see cref="TakenOverRows"/>).
        /// </summary>
        public HashSet<Guid> Activations { get; } = [];

        /// <summary>The legacy ids whose rows go from the table of <paramref name="model"/>.</summary>
        public HashSet<string> Deleting(Type model)
        {
            HashSet<string> ids = [.. Tables.GetValueOrDefault(model) ?? []];
            if (model == typeof(V4Models.CarbIntake))
                ids.UnionWith(MealCarbs.Values.Select(c => LegacyIdCase.Stored(c.LegacyId)!));
            return ids;
        }

        public DropCause CauseOf(string legacyId) => Causes.GetValueOrDefault(LegacyIdCase.Stored(legacyId)!);
    }

    /// <summary>Why <see cref="DropAbsentAsync"/> removes a treatment's rows.</summary>
    private enum DropCause
    {
        /// <summary>The treatment's upload no longer writes them.</summary>
        Reclassified,

        /// <summary>An applied upstream edit no longer writes them.</summary>
        UpstreamEdit,

        /// <summary>An applied upstream edit left the record with nothing to store, such as a dose with no insulin.</summary>
        UpstreamEmptied,
    }

    private static string AuditReason(DropCause cause) =>
        cause == DropCause.UpstreamEmptied ? "treatment_emptied_upstream" : "treatment_reclassified";

    private static DuplicateDelete DuplicatesOf(DropCause cause) =>
        cause == DropCause.Reclassified ? DuplicateDelete.EveryCopy : DuplicateDelete.PromoteSurvivor;

    private void LogDropped(DropCause cause, int count, string recordType) =>
        Logger.LogInformation("Removed {Count} {RecordType} rows under {Reason}", count, recordType, AuditReason(cause));

    /// <summary>
    /// Removes <paramref name="drop"/> in one transaction and settles after its commit, as the context this
    /// decomposer opens reads. The meal carbs are removed as <paramref name="writer"/>, and what went is handed to
    /// <paramref name="announce"/>.
    /// </summary>
    private async Task<HashSet<string>> DropAsync(
        Drop drop, IAuditContext writer, Func<Removals, WriteOrigin, CancellationToken, Task> announce, WriteOrigin origin,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        string[] spanDrops = drop.SpansRead || drop.Spans.Count == 0
            ? [.. drop.Spans]
            : [.. await StoredTreatmentSpans(db, [.. drop.Spans]).Select(s => s.LegacyId!).Distinct().ToListAsync(ct)];
        drop = await SparingMealCarbsInDoubtAsync(db, drop, ct);

        Removals removed;
        using (SystemAttributedBatchWrites(_auditContext))
            removed = await db.ExecuteInTransactionJudgedByCommitAsync(
                token => DropRowsAsync(db, drop, spanDrops, writer, token), standsWithoutCheck: _ => false, ct: ct);

        await SettleAfterDeleteAsync(removed, announce, origin, ct);
        return [.. drop.Tables.Values.SelectMany(ids => ids).Concat(spanDrops)
            .Concat(drop.MealCarbs.Keys).Concat(drop.UnkeyedMealCarbs.Keys)];
    }

    /// <summary>
    /// <paramref name="drop"/> without the meal carbs that the meals sent without them may not have lost. Reads serve
    /// a group's carbs with one of its boluses (<see cref="LegacyTreatmentTables.MealHalf{T}"/>), so any other is sent
    /// without carbs that no one took out. The carbs go only with the bolus that was served with them before the
    /// batch, and stay when the caller's history clamp hides which one that was. Those under the legacy id of another live
    /// bolus are that bolus's: a client that read the larger dose before the two shared a group sends it without them. An
    /// edit of the dose takes them out all the same when reads hide that bolus: no client has them with another.
    /// </summary>
    private static async Task<Drop> SparingMealCarbsInDoubtAsync(NocturneDbContext db, Drop drop, CancellationToken ct)
    {
        List<(string Meal, V4Models.CarbIntake Carbs)> losing =
            [.. drop.MealCarbs.Concat(drop.UnkeyedMealCarbs).Select(m => (m.Key, m.Value))];
        if (losing.Count == 0)
            return drop;

        Guid[] groups = [.. losing.Select(m => m.Carbs.CorrelationId).OfType<Guid>().Distinct()];
        var boluses = (await db.Boluses.AsNoTracking()
                .Where(b => b.CorrelationId != null && groups.Contains(b.CorrelationId.Value))
                .Select(b => new { Group = b.CorrelationId!.Value, b.Id, b.LegacyId, b.Insulin, b.IsDuplicate })
                .ToListAsync(ct))
            .ToLookup(b => b.Group);
        var mealsLosing = losing.Select(m => (m.Carbs.Id, m.Meal)).ToHashSet();
        var inDoubt = await UnkeyedInDoubtAsync(
            db, [.. drop.UnkeyedMealCarbs.Where(m => !drop.Edited.Contains(m.Key)).Select(m => m.Value)], ct);

        bool WereServedWithALosingMeal(V4Models.CarbIntake carbs)
        {
            var sharing = carbs.CorrelationId is { } group ? boluses[group].Where(b => !b.IsDuplicate).ToList() : [];
            if (sharing.Count == 0)
                return true;

            List<V4Models.Bolus> before = [];
            foreach (var bolus in sharing)
            {
                var dose = bolus.LegacyId is { } id && drop.StoredDoses.TryGetValue(LegacyIdCase.Stored(id)!, out var held)
                    ? held
                    : bolus.Insulin;
                if (dose is null && sharing.Count > 1)
                    return false;
                before.Add(new V4Models.Bolus { Id = bolus.Id, Insulin = dose ?? 0 });
            }

            var served = LegacyTreatmentTables.MealHalf(before)!;
            return LegacyIdCase.Stored(sharing.First(b => b.Id == served.Id).LegacyId) is { } meal
                && mealsLosing.Contains((carbs.Id, meal));
        }

        bool AreOfAnotherBolus(string meal, V4Models.CarbIntake carbs) =>
            LegacyIdCase.Stored(carbs.LegacyId) is { Length: > 0 } own && own != LegacyIdCase.Stored(meal)
            && carbs.CorrelationId is { } group && boluses[group].Any(b => LegacyIdCase.Stored(b.LegacyId) == own && !(b.IsDuplicate && drop.Edited.Contains(meal)));

        List<Guid> spared = [];
        foreach (var going in new[] { drop.MealCarbs, drop.UnkeyedMealCarbs })
        {
            foreach (var (meal, carbs) in going.ToList())
            {
                if (PartsApartScope.HoldsCarbs(carbs.Id)
                    || (!AreOfAnotherBolus(meal, carbs) && WereServedWithALosingMeal(carbs) && !inDoubt.Contains(carbs.Id)))
                    continue;
                going.Remove(meal);
                spared.Add(carbs.Id);
            }
        }

        return drop with
        {
            KeptRows = new Dictionary<Type, Guid[]>(drop.KeptRows)
            {
                [typeof(V4Models.CarbIntake)] = [.. drop.KeptRows.GetValueOrDefault(typeof(V4Models.CarbIntake)) ?? [], .. spared],
            },
        };
    }

    /// <summary>
    /// The row ids of <paramref name="unkeyed"/>, meal carbs with no legacy id, that stay whichever bolus is sent
    /// without them: those beside other carbs of the group. Once the served carbs are gone the next ones are served, and
    /// the same upload sent again would take those.
    /// </summary>
    private static async Task<HashSet<Guid>> UnkeyedInDoubtAsync(
        NocturneDbContext db, IReadOnlyCollection<V4Models.CarbIntake> unkeyed, CancellationToken ct)
    {
        if (unkeyed.Count == 0)
            return [];

        Guid[] groups = [.. unkeyed.Select(c => c.CorrelationId).OfType<Guid>().Distinct()];
        var stored = (await db.CarbIntakes.AsNoTracking()
                .Where(c => c.CorrelationId != null && groups.Contains(c.CorrelationId.Value))
                .Select(c => new { Group = c.CorrelationId!.Value, c.Id, c.SyncIdentifier, c.IsDuplicate })
                .ToListAsync(ct))
            .ToLookup(c => c.Group);

        bool InDoubt(V4Models.CarbIntake carbs) =>
            carbs.CorrelationId is not { } group
            || !stored[group].Any(c => c.Id == carbs.Id)
            || stored[group].Any(c => c.Id != carbs.Id && !c.IsDuplicate && FoodLogCarbs.ServedToLoops(c.SyncIdentifier));

        return [.. unkeyed.Where(InDoubt).Select(c => c.Id)];
    }

    private async Task<Removals> DropRowsAsync(
        NocturneDbContext db, Drop drop, string[] spanDrops, IAuditContext writer, CancellationToken ct)
    {
        var removed = new Removals();
        foreach (var table in DecomposedTreatmentTables.All)
        {
            // Before the table's own drop, which takes the copies of its rows as the system: the writer's delete of
            // meal carbs that are such a copy is the one that keeps their connector from storing them again.
            var mealCarbsWent = table.Model == typeof(V4Models.CarbIntake) && await SoftDeleteMealCarbsAsync(table) > 0;
            if (mealCarbsWent || drop.Tables.ContainsKey(table.Model))
                removed.Written.Add(table.Model);

            if (drop.Tables.TryGetValue(table.Model, out var dropIds))
            {
                foreach (var byCause in dropIds.GroupBy(drop.CauseOf))
                {
                    var count = await SoftDeleteAsync(
                        table, [.. byCause], _auditContext, AuditReason(byCause.Key), DuplicatesOf(byCause.Key));
                    LogDropped(byCause.Key, count, table.Model.Name);
                }
            }
        }

        Guid[] keptSpans = spanDrops.Length == 0
            ? []
            :
            [
                .. await DecomposedTreatmentTables.LockSpansAsync(db, spanDrops, ct),
                .. drop.KeptRows.GetValueOrDefault(typeof(StateSpan)) ?? [],
                .. await SpanRowIdsAsync(db, drop.KeptSpans, ct),
                .. await MovedFromASourceAsync(db, StoredTreatmentSpans(db, spanDrops), ofASource: false, ct),
            ];
        foreach (var byCause in spanDrops.GroupBy(drop.CauseOf))
        {
            var dropped = 0;
            foreach (var (rows, copies) in await db.SparingAsync(
                StoredTreatmentSpans(db, [.. byCause]), keptSpans, DuplicatesOf(byCause.Key), ct))
                dropped += removed.Add(
                    typeof(StateSpan), await db.AuditedSoftDeleteWithIdsAsync(rows, _auditContext, AuditReason(byCause.Key), copies, ct));
            LogDropped(byCause.Key, dropped, nameof(StateSpan));
        }

        if (spanDrops.Length > 0)
            removed.Written.Add(typeof(StateSpan));
        await DeleteSuspensionsOfAsync(
            db, removed, new([.. drop.Tables.GetValueOrDefault(typeof(V4Models.DeviceEvent)) ?? []], []),
            AuditReason(DropCause.Reclassified), DuplicateDelete.PromoteSurvivor, ct);
        removed.Activations.UnionWith(drop.Activations);
        return removed;

        async Task<int> SoftDeleteAsync(
            DecomposedTreatmentTable table, string[] ids, IAuditContext audit, string reason, DuplicateDelete copies) =>
            removed.Add(table.Model, await table.SoftDeleteAsync(
                db, ids, source: null, audit, reason, copies, drop.KeptRows.GetValueOrDefault(table.Model) ?? [], ct));

        async Task<int> SoftDeleteMealCarbsAsync(DecomposedTreatmentTable carbs)
        {
            var dropped = 0;
            foreach (var byCause in drop.UnkeyedMealCarbs.GroupBy(m => drop.CauseOf(m.Key), m => m.Value))
            {
                Guid[] ids = [.. byCause.Select(c => c.Id).Distinct()];
                Guid[] groups = [.. byCause.Select(c => c.CorrelationId).OfType<Guid>().Distinct()];
                var unkeyed = db.CarbIntakes.Where(c =>
                    ids.Contains(c.Id) && (c.LegacyId == null || c.LegacyId == "")
                    && c.CorrelationId != null && groups.Contains(c.CorrelationId.Value));
                foreach (var (rows, copies) in await db.SparingAsync(
                    unkeyed, drop.KeptRows.GetValueOrDefault(typeof(V4Models.CarbIntake)) ?? [], DuplicatesOf(byCause.Key), ct))
                    dropped += removed.Add(
                        carbs.Model, await db.AuditedSoftDeleteWithIdsAsync(rows, writer, AuditReason(byCause.Key), copies, ct));
            }

            foreach (var byCause in drop.MealCarbs.GroupBy(m => drop.CauseOf(m.Key), m => m.Value.LegacyId!))
                dropped += await SoftDeleteAsync(
                    carbs, [.. byCause.Distinct(StringComparer.Ordinal)], writer, AuditReason(byCause.Key), DuplicatesOf(byCause.Key));
            return dropped;
        }
    }

    /// <summary>
    /// Reports a record whose row a write left as it was as updated when its treatment lost other
    /// rows (<see cref="DropAbsentAsync"/>), so the treatment is announced as the edit it is.
    /// </summary>
    private static void ReportReclassifiedAsUpdated(V4Models.DecompositionResult result, HashSet<string> reclassified)
    {
        if (reclassified.Count == 0)
            return;

        var changed = result.UnchangedRecords
            .Where(r => r is V4Models.IV4Record { LegacyId: { } id } && reclassified.Contains(id))
            .ToList();
        foreach (var record in changed)
        {
            result.UnchangedRecords.Remove(record);
            result.UpdatedRecords.Add(record);
        }
    }

    /// <summary>The live spans of <see cref="DecomposedTreatmentKeys.TreatmentSpanCategories"/> stored under <paramref name="legacyIds"/>.</summary>
    private static IQueryable<StateSpanEntity> StoredTreatmentSpans(NocturneDbContext db, string[] legacyIds)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        return TreatmentSpans(db).Where(s => s.LegacyId != null && forms.Contains(s.LegacyId));
    }

    private static IQueryable<StateSpanEntity> TreatmentSpans(NocturneDbContext db)
    {
        string[] categories = [.. DecomposedTreatmentKeys.TreatmentSpanCategories];
        return db.StateSpans.Where(s => categories.Contains(s.Category));
    }

    private static Dictionary<string, object>? BuildProfileMetadata(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>();

        if (!string.IsNullOrEmpty(treatment.Profile))
            metadata[ProfileSpanMetadata.ProfileNameKey] = treatment.Profile;

        if (!string.IsNullOrEmpty(treatment.ProfileJson))
            metadata[ProfileSpanMetadata.ProfileJsonKey] = treatment.ProfileJson;

        if (treatment.Percentage.HasValue)
            metadata[ProfileSpanMetadata.PercentageKey] = treatment.Percentage.Value;

        if (treatment.CircadianPercentageProfile == true)
            metadata[ProfileSpanMetadata.CircadianPercentageProfileKey] = true;

        if (treatment.Timeshift is { } timeshift)
        {
            var unit = ProfileSpanMetadata.UnitOfUploadedTimeshift(
                timeshift, treatment.EnteredBy, UploadedAppFields.AppOf(treatment),
                treatment.OriginalProfileName);
            metadata[ProfileSpanMetadata.TimeshiftKey] = ProfileSpanMetadata.ToHours(timeshift, unit);
            metadata[ProfileSpanMetadata.UploadedTimeshiftKey] = timeshift;
            metadata[ProfileSpanMetadata.TimeshiftUnitKey] = ProfileSpanMetadata.UnitName(unit);
        }

        if (!string.IsNullOrEmpty(treatment.Reason))
            metadata["reason"] = treatment.Reason;

        if (!string.IsNullOrEmpty(treatment.OriginalProfileName))
            metadata[ProfileSpanMetadata.OriginalProfileNameKey] = treatment.OriginalProfileName;

        if (treatment.OriginalDuration is { } originalDuration)
            metadata[ProfileSpanMetadata.OriginalDurationKey] = originalDuration;

        metadata.KeepUploadedLength(treatment);

        AddServedTreatmentFields(metadata, treatment);
        AddInsulinContext(metadata, treatment);

        return metadata.Count > 0 ? metadata : null;
    }

    private static Dictionary<string, object> BuildEffectiveProfileMetadata(Treatment treatment)
    {
        var metadata = EffectiveProfileSwitch.Metadata(treatment);
        AddServedTreatmentFields(metadata, treatment);
        AddInsulinContext(metadata, treatment);
        return metadata;
    }

    private static void AddInsulinContext(Dictionary<string, object> metadata, Treatment treatment)
    {
        var icfg = AapsInsulin.Read(treatment);
        if (icfg is not null)
        {
            metadata["insulinName"] = icfg.InsulinName;
            metadata["insulinDia"] = icfg.Dia.ToString("F1", CultureInfo.InvariantCulture);
            metadata["insulinPeak"] = icfg.Peak.ToString();
            if (icfg.Concentration is { } concentration)
                metadata["insulinConcentration"] = concentration.ToString();
        }
    }

    private static Dictionary<string, object>? BuildOverrideMetadata(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
        };

        if (!string.IsNullOrEmpty(treatment.Reason))
            metadata["reason"] = treatment.Reason;

        if (!string.IsNullOrEmpty(treatment.ReasonDisplay))
            metadata["reasonDisplay"] = treatment.ReasonDisplay;

        if (treatment.TargetTop.HasValue)
            metadata["targetTop"] = treatment.TargetTop.Value;

        if (treatment.TargetBottom.HasValue)
            metadata["targetBottom"] = treatment.TargetBottom.Value;

        if (treatment.InsulinNeedsScaleFactor.HasValue)
            metadata["insulinNeedsScaleFactor"] = treatment.InsulinNeedsScaleFactor.Value;

        if (!string.IsNullOrEmpty(treatment.DurationType))
            metadata["durationType"] = treatment.DurationType;

        metadata.KeepUploadedLength(treatment);

        if (treatment.IsTrioExercise())
        {
            metadata[LegacyTreatmentTables.UploadedEventTypeKey] = TreatmentTypes.Exercise;
            if (!string.IsNullOrWhiteSpace(treatment.Notes))
                metadata["name"] = treatment.Notes;
        }

        KeepUploadedFields(metadata, treatment, LegacyTreatmentTables.UploadedOverrideFields);

        AddServedTreatmentFields(metadata, treatment);

        return metadata.Count > 0 ? metadata : null;
    }

    /// <summary>Copies each of <paramref name="keys"/> the treatment was uploaded with, with its JSON type.</summary>
    private static void KeepUploadedFields(
        Dictionary<string, object> metadata, Treatment treatment, IEnumerable<string> keys)
    {
        var uploaded = keys
            .Select(key => (Key: key, Value: treatment.AdditionalProperties?.GetValueOrDefault(key)))
            .Where(field => field.Value is not (null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined }));
        foreach (var (key, value) in uploaded)
            metadata[key] = value is JsonElement element ? element.Clone() : value!;
    }

    private static Dictionary<string, object> BuildExerciseMetadata(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
        };

        metadata.KeepUploadedLength(treatment);

        AddServedTreatmentFields(metadata, treatment);

        return metadata;
    }

    /// <remarks>
    /// The length is kept whoever sent it, whole when no uploader did (<see cref="Treatment.DisownDuration"/>): an
    /// open-ended suspension has no end to serve one from, and a running mode can end it.
    /// </remarks>
    private static Dictionary<string, object> BuildLoopSuspensionMetadata(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
        };

        metadata.KeepUploadedLength(treatment);
        if (treatment is { HasSetDuration: true, Duration: { } duration })
            metadata.TryAdd(StateSpanMetadataExtensions.UploadedDurationKey, Math.Round(duration));

        if (treatment.OriginalDuration is { } originalDuration)
            metadata[ProfileSpanMetadata.OriginalDurationKey] = originalDuration;

        if (!string.IsNullOrEmpty(treatment.Reason))
            metadata["reason"] = treatment.Reason;

        KeepUploadedFields(metadata, treatment, OfflineMarkers.UploadedFields);

        AddServedTreatmentFields(metadata, treatment);

        return metadata;
    }

    private static Dictionary<string, object>? BuildTemporaryTargetMetadata(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>();

        // Nightscout stores a "Temporary Target Cancel" under that eventType, and finds it by it.
        if (treatment.EventType is { } eventType
            && !string.Equals(eventType, TreatmentTypes.TemporaryTarget, StringComparison.Ordinal))
            metadata[LegacyTreatmentTables.UploadedEventTypeKey] = eventType;

        metadata.KeepUploadedLength(treatment);

        if (treatment.TargetTop.HasValue)
            metadata["targetTop"] = treatment.TargetTop.Value;

        if (treatment.TargetBottom.HasValue)
            metadata["targetBottom"] = treatment.TargetBottom.Value;

        if (!string.IsNullOrEmpty(treatment.Reason))
            metadata["reason"] = treatment.Reason;

        if (!string.IsNullOrEmpty(treatment.Units))
            metadata["units"] = treatment.Units;

        AddServedTreatmentFields(metadata, treatment);

        return metadata.Count > 0 ? metadata : null;
    }

    /// <summary>
    /// The upload fields every span <see cref="LegacyTreatmentTables.StateSpanTables"/> serves, and every
    /// activation <see cref="LegacyProfileActivationTable"/> serves, reads back
    /// (<see cref="LegacyTreatmentTables.RestoreServedFields"/>). <c>notes</c> lives here rather than in a
    /// Note of its own, which would serve the treatment twice.
    /// </summary>
    private static void AddServedTreatmentFields(Dictionary<string, object> metadata, Treatment treatment)
    {
        UploadedAppFields.KeepInMetadata(metadata, treatment);

        if (!string.IsNullOrEmpty(treatment.Notes))
            metadata[LegacyTreatmentTables.NotesKey] = treatment.Notes;

        if (!string.IsNullOrEmpty(treatment.SyncIdentifier))
            metadata[LegacyTreatmentTables.SyncIdentifierKey] = treatment.SyncIdentifier;

        if (!string.IsNullOrEmpty(treatment.InsulinType))
            metadata[LegacyTreatmentTables.InsulinTypeKey] = treatment.InsulinType;

        if (TreatmentUploadedTimestamp.Uploaded(treatment) is { } timestamp)
            metadata[LegacyTreatmentTables.UploadedTimestampKey] = timestamp;

        UploadedPumpFields.KeepInMetadata(metadata, treatment);
        TreatmentClientId.KeepInMetadata(metadata, treatment);
        UploadedRest.KeepInMetadata(metadata, treatment);

        metadata[StateSpanMetadataExtensions.UtcOffsetKey] = treatment.UtcOffset ?? 0;
    }

    #endregion

    #region Batch Decomposition

    /// <inheritdoc />
    /// <remarks>
    /// Four phases, each a fixed number of queries whatever the batch's size: the preload (the rows
    /// stored under the batch's legacy ids, its pumps and their patient-device links, and the meal carbs
    /// paired with its stored boluses), the models built in memory, one bulk upsert per table (profile
    /// activations settled in memory first), then the pump-mode spans around the stored suspend and resume
    /// events, the pump suspension fold over them and the span writes in bulk. What a treatment no longer
    /// writes is dropped after its records are stored (<see cref="DropAbsentAsync"/>), in at most two
    /// transactions for the batch. A legacy id the batch sends
    /// more than once is written as its last version that writes anything, or, when that one is refused, as the
    /// one before it, also where the refused one was stored in part. That earlier version is written after the rest of
    /// the batch.
    /// </remarks>
    public Task<TreatmentDecomposition> DecomposeBatchAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, CancellationToken ct = default,
        TreatmentDecomposition? into = null) =>
        WriteBatchAsync(treatments, origin, editing: false, into, EarlierVersionPasses, ct);

    /// <inheritdoc />
    public Task<TreatmentDecomposition> EditBatchAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, TreatmentDecomposition? into = null,
        CancellationToken ct = default) =>
        WriteBatchAsync(treatments, origin, editing: true, into, EarlierVersionPasses, ct);

    /// <summary>
    /// The body of <see cref="DecomposeBatchAsync"/> and <see cref="EditBatchAsync"/>. A batch that is
    /// <c>editing</c> stored treatments keeps the sync key of every part already stored and gives a part it adds
    /// the key of the stored ones, so no write claims a stored treatment
    /// (<see cref="StoredDataSourceExtensions.EditKeepingSyncKey(ISourcedEntity, Action)"/>).
    /// </summary>
    private async Task<TreatmentDecomposition> WriteBatchAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, bool editing, TreatmentDecomposition? into,
        int earlierPasses, CancellationToken ct)
    {
        var result = into ?? new TreatmentDecomposition();
        if (treatments.Count == 0)
            return result;

        // InvalidUploads gives earlier versions the validity of the last, which must not outlive a refusal of it.
        List<bool?> sentValidity = [.. treatments.Select(t => t.IsValid)];

        var superseded = await WriteLastVersionsAsync(treatments, origin, editing, result, ct);
        List<(int Refused, IReadOnlyList<int> Earlier)> refused =
            [.. superseded.Where(v => result.Rejected.ContainsKey(v.Key)).Select(v => (v.Key, v.Value))];
        if (refused.Count == 0)
            return result;

        foreach (var index in refused.SelectMany(r => r.Earlier))
            treatments[index].IsValid = sentValidity[index];

        if (earlierPasses == 0)
        {
            foreach (var (last, versions) in refused)
            {
                foreach (var index in versions)
                    result.Reject(index, result.Rejected[last]);
            }

            return result;
        }

        List<int> indices = [.. refused.SelectMany(r => r.Earlier).Order()];
        var earlier = new TreatmentDecomposition();
        var completed = false;
        try
        {
            await WriteBatchAsync([.. indices.Select(i => treatments[i])], origin, editing, earlier, earlierPasses - 1, ct);
            completed = true;
        }
        finally
        {
            var legacyIds = indices.Select(i => treatments[i].Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
            result.TakeEarlierVersions(indices, completed ? legacyIds : new HashSet<string>(), earlier);
        }

        return result;
    }

    /// <summary>
    /// How often a batch goes back to the versions before refused ones. Each pass costs the queries of a batch, so when
    /// that many versions of a treatment are refused in a row, the ones before them are refused with them.
    /// </summary>
    private const int EarlierVersionPasses = 5;

    /// <summary>Writes the last version of each legacy id of the batch (<see cref="Writing"/>).</summary>
    /// <returns>The indices of the versions each written one stands for, by its own index.</returns>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> WriteLastVersionsAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, bool editing, TreatmentDecomposition result,
        CancellationToken ct)
    {
        var heldBefore = result.HeldByAnother.Count;
        using var untold = UntoldGroups.Watch(origin);

        await SettleIdentitiesAsync(treatments, ct);
        var echoes = await PointAtStoredTreatmentsAsync(treatments, ct);

        var stored = await LoadStoredAsync(treatments.Select(t => t.Id), ct);
        var classifications = await ClassifyAsync(treatments, stored, echoes, ct);
        stored = stored with { OfAnother = HeldForAnotherRecord(treatments, classifications) };
        var storedCorrelations = stored.CorrelationIds();
        foreach (var id in treatments.Select(t => t.Id).OfType<string>())
        {
            if (PartsApartScope.Of(id) is { } apart)
                storedCorrelations.TryAdd(id, apart.CorrelationId ?? Guid.CreateVersion7());
        }

        var correlationIds = new Dictionary<string, Guid>(storedCorrelations, StringComparer.Ordinal);
        var leftCarbs = await LoadLeftCarbsAsync(treatments, stored, correlationIds, ct);
        var batch = treatments
            .Select((t, i) => new BatchTreatment(i, t, classifications[i], CorrelationIdFor(t.Id, correlationIds))
            {
                Edits = editing,
                RewritesItsSpan = !NightscoutPull.IsUnderWay,
            })
            .ToList();
        result.Begin([.. batch.Select(b => b.CorrelationId)]);
        result.CorrelationId = (batch.FirstOrDefault(b => !b.Classification.ProducesNothing) ?? batch[0]).CorrelationId;

        var replaceable = await ReplaceableTempBasalsAsync(batch, stored, echoes, ct);
        var deletedByUser = await _keys.GetDeletedAfterReplacedAsync(
            [.. treatments.Where(t => t.IsValid != false).Select(t => t.Id).OfType<string>().Except(storedCorrelations.Keys)], ct);
        var (lastVersions, superseded) = Writing(batch, stored, echoes, replaceable, deletedByUser, result);
        var invalid = await SortInvalidAsync(lastVersions, batch, stored, result, ct);
        var writing = invalid.Writing;
        using var announcements = UploadedAnnouncements.Open(
            writing.Where(w => w.Treatment.IsAnnouncement == true || w.Classification.IsAnnouncement)
                .Select(w => (w.Index, w.Treatment, w.CorrelationId)),
            stored.LegacyIds());
        // The Nightscout connector and an import count such a document themselves, and its owner still has it there.
        if (!ReadFromNightscout)
        {
            foreach (var treatment in writing.Where(w => w.Treatment.IsValid != false && UnreadDoseFields.LeftOut(w.Treatment).Count > 0))
                result.LeaveDoseOut(treatment.Index);
        }

        var devices = await ResolvePumpsAsync(writing, ct);
        var links = await _deviceService.GetPatientDeviceLinksAsync(devices.Values, ct);
        var sentWithoutCarbs = writing.Where(w => !w.Classification.Writes<V4Models.CarbIntake>())
            .Select(w => w.Treatment.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var mealCarbs = await LoadMealCarbsAsync(
            writing.Select(w => w.Treatment.Id), sentWithoutCarbs, stored, storedCorrelations, ct);
        await LeaveCarbsOfDeletedOnesAsync(writing, mealCarbs, ct);
        foreach (var id in writing.Select(w => w.Treatment.Id).OfType<string>())
        {
            if (PartsApartScope.Of(id)?.Carbs is { } apart)
                mealCarbs[id] = new MealCarbs(new StoredCarbIntake(apart, Hidden: false), OfBolusWriter: true);
        }

        stored = stored with { MealCarbs = mealCarbs.ToDictionary(m => m.Key, m => m.Value.Record, StringComparer.Ordinal) };
        using var restated = OpenRestatedScope(
            [
                .. treatments.Select(t => t.Id), .. mealCarbs.Values.Select(c => c.Record.LegacyId),
                .. treatments.Select(t => ExtendedPartScope.Of(t.Id)?.LegacyId),
                .. treatments.Select(t => PartsApartScope.Of(t.Id)?.Calculation?.LegacyId),
            ]);

        var models = new BatchModels();
        models.CarbsTakenBack.UnionWith(writing
            .Where(w => w.Treatment.Id is { } id && mealCarbs.GetValueOrDefault(id)?.Record.LegacyId is { Length: > 0 } carbsId
                && invalid.Invalidating.Any(i => i.Index > w.Index && i.Treatment.Id == LegacyIdCase.Stored(carbsId)))
            .Select(w => w.Treatment.Id!));
        using var sentKeys = new SentKeyAnswer(result, models);
        var upstreamEdits = new List<(BatchTreatment Treatment, PlannedIdentity Edit)>();
        // The halves of a split meal are refused together: carbs stored without their insulin would count alone.
        static string? MealOf(BatchTreatment half) => LegacyIdCase.Stored(half.Treatment.PreBolusMealId) ?? half.Treatment.Id;
        var refusedMeals = writing.Where(w => stored.MovesHiddenRow(w, mealCarbs)).Select(MealOf).ToHashSet(StringComparer.Ordinal);
        foreach (var treatment in writing)
        {
            var pulledSource = treatment.Treatment.DataSource;
            if (UpstreamEditOf(treatment.Treatment) is { } edit)
            {
                upstreamEdits.Add((treatment, edit));
                treatment.Treatment.DataSource = edit.Owner;
            }

            try
            {
                if (refusedMeals.Contains(MealOf(treatment)))
                    throw new HistoryClampRefusalException();
                Build(treatment, devices, links, stored, storedCorrelations, mealCarbs, leftCarbs, models);
            }
            catch (TreatmentMappingException ex)
            {
                result.Reject(treatment.Index, ex);
            }
            catch (HistoryClampRefusalException ex)
            {
                result.Reject(treatment.Index, ex);
            }
            finally
            {
                treatment.Treatment.DataSource = pulledSource;
            }
        }

        await LeaveNotesToServedAsync(models.Notes, stored, result, ct);

        // A record belongs to the treatment its legacy id names, not to its group: a meal's bolus and
        // its separately keyed carbs share a group. A record whose legacy id names no treatment of the
        // batch belongs to its group's: one of a treatment sent without an id, whose group is its own,
        // or carbs written under the key of their stored meal half (Build).
        var byLegacyId = writing.Where(w => w.Treatment.Id is not null)
            .ToDictionary(w => w.Treatment.Id!, w => w.Index, StringComparer.Ordinal);
        var groups = writing.Where(w => !result.Rejected.ContainsKey(w.Index))
            .GroupBy(w => w.CorrelationId).ToDictionary(g => g.Key, g => g.Last().Index);
        int? TreatmentOf(V4Models.IV4Record record) =>
            record.LegacyId is { } id && byLegacyId.TryGetValue(id, out var index) ? index
            : record.CorrelationId is { } group && groups.TryGetValue(group, out index) ? index
            : null;

        // Carbs whose id the batch writes under are not dropped with their meal: the treatment sent under it decides
        // what becomes of them, even when it is refused. An echo in the batch keeps them too, and so does a treatment
        // left out of it (LeftOutTreatments), since the source still serves them. A pull asks its source about the others
        // (ServedRecords), before the batch deletes or writes a record; when it does not answer, the batch stops
        // there. An upload that writes nothing, such as an unsupported type or an invalid one, keeps nothing.
        var sentCarbs = models.CarbIntakes.Select(c => c.LegacyId).ToHashSet();
        var echoed = echoes.Select(e => LegacyIdCase.Stored(e.Id)).ToHashSet();
        var leftOut = new Lazy<LeftOutRecords>(ReadLeftOut);
        async Task<bool> OutliveMealAsync(V4Models.CarbIntake carbs, Treatment meal)
        {
            var carbsKey = LegacyIdCase.Stored(carbs.LegacyId)!;
            return sentCarbs.Contains(carbs.LegacyId) || byLegacyId.ContainsKey(carbsKey)
                || echoed.Contains(carbsKey) || leftOut.Value.ServesCarbs(carbsKey)
                || await StayedHereAsync(carbs, meal)
                || await ServedRecords.StillServedAsync(
                    new StoredMealCarbs(carbsKey, carbs.Id, carbs.Timestamp, carbs.Carbs > 0, meal), ct);
        }

        // A pump connector's half of a meal is not sent with the other, so a document without carbs never held it.
        async Task<bool> StayedHereAsync(V4Models.CarbIntake carbs, Treatment meal) =>
            ReadFromNightscout && !(meal.Carbs > 0) && V4TreatmentChanges.IsOfAConnector(carbs.DataSource)
            && !(await _keys.GetSentRowsAsync([carbs.Id], ct)).Contains(carbs.Id);

        foreach (var (meal, carbs) in models.AbsentMealCarbs.ToList())
        {
            if (await OutliveMealAsync(carbs, treatments[byLegacyId[meal]]))
                models.AbsentMealCarbs.Remove(meal);
        }

        KeepMealCarbsOfOtherWriters(models, mealCarbs);
        await KeepUnkeyedMealCarbsUnknownToSourceAsync(models, ct);
        var written = writing.ToDictionary(w => w.Index, w => w.Treatment);
        var split = await ReadSplitMealsAsync(writing, stored, ct);
        var planned = DropOf(models.Classified, stored, models, split.Waiting.Keys.ToHashSet(StringComparer.Ordinal));
        if (planned.TakesAny)
        {
            stored = stored with
            {
                Served = await LoadServedAsync(planned, echoed, leftOut.Value, stored, ct),
                ServedSpans = leftOut.Value.IdsOf(typeof(StateSpan)),
            };
            stored = stored with
            {
                ServedCopies = await AskForCopiesAsync(
                    planned, invalid.Invalidating.Select(t => t.Treatment.Id!).ToHashSet(StringComparer.Ordinal), stored,
                    id => treatments[byLegacyId[id]], ct),
            };
        }

        await SettleInvalidAsync(invalid, links, stored, storedCorrelations, OutliveMealAsync, result, origin, ct);
        var takenOver = new TakenOverRows(planned, stored, result, TreatmentOf, written);
        NoteRetyped(models.Classified, stored, models);

        // Before the first write, so no part of a treatment is stored when another part's sync key names a hidden row.
        if (stored.Clamped)
        {
            await RefuseMovesAsync(_repositories.Boluses, models.Boluses);
            await RefuseMovesAsync(_repositories.CarbIntakes, models.CarbIntakes);
            await RefuseMovesAsync(_repositories.BolusCalculations, models.BolusCalculations);
            await RefuseMovesAsync(_repositories.BGChecks, models.BGChecks);
            await RefuseMovesAsync(_repositories.Notes, models.Notes);
            await RefuseMovesAsync(_repositories.DeviceEvents, models.DeviceEvents);
            await RefuseMovesAsync(_repositories.TempBasals, models.TempBasals);
        }

        async Task RefuseMovesAsync<TRecord>(IBulkUpsertRepository<TRecord> repository, List<TRecord> records)
            where TRecord : class, V4Models.IV4Record
        {
            if (records.Count == 0)
                return;
            foreach (var record in await repository.FindRefusedMovesAsync(records, takenOver.By<TRecord>(records), ct))
            {
                if (TreatmentOf(record) is not { } index)
                    continue;
                var meal = MealOf(writing.First(w => w.Index == index));
                foreach (var half in writing.Where(w => w.Index == index || (meal is not null && MealOf(w) == meal)))
                    result.Reject(half.Index, new HistoryClampRefusalException());
            }
        }

        // Device events, temp basals and spans are written after the first drop, so a tracker, a temp basal's
        // insulin and the spans' ends are settled without what the batch re-typed.
        static bool WritesAfterFirstDrop(BatchTreatment treatment) =>
            treatment.Classification.Writes<V4Models.DeviceEvent>() || treatment.Classification.Writes<V4Models.TempBasal>()
            || treatment.Classification.WritesSpan;

        async Task DropAcceptedAsync(Func<BatchTreatment, bool> among)
        {
            var keepingCarbs = KeepingCarbs(written, result);
            keepingCarbs.UnionWith(split.Keeping(result.Rejected.ContainsKey).Select(m => m.Key));
            var drop = DropOf(
                models.Classified.Where(t => !result.Rejected.ContainsKey(t.Index) && among(t)), stored, models, keepingCarbs);
            drop = drop with
            {
                KeptRows = drop.Tables.Keys.Append(typeof(V4Models.CarbIntake)).Append(typeof(StateSpan)).Distinct()
                    .ToDictionary(model => model, model => KeptRows(model, drop.Deleting(model), drop.UnkeyedMealCarbs.Keys, stored, result)),
                KeptSpans = KeptSpans(drop, stored, result),
                StoredDoses = stored.Group.Where(r => r.Model == typeof(V4Models.Bolus))
                    .Select(r => r.LegacyId).Distinct(StringComparer.Ordinal)
                    .ToDictionary(id => id, id => StoredUnder(stored.Of<V4Models.Bolus>(), id)?.Insulin, StringComparer.Ordinal),
            };
            // The records that replace these rows are committed, so a cancelled request still drops them.
            ReportReclassifiedAsUpdated(result, await DropAbsentAsync(drop, stored.Clamped, origin, CancellationToken.None));
        }

        HashSet<string> appliedInPart;
        using (origin == WriteOrigin.Live ? null : SystemAttributedBatchWrites(_auditContext))
        {
            await UpdateMealCarbsAsync(models, result, TreatmentOf, origin, ct);
            await LinkInsulinsAsync(models.Boluses, models.Activations, ct);
            await WriteActivationsAsync(models.Activations, stored, result, takenOver, TreatmentOf, origin, ct);

            if (models.Boluses.Count > 0)
                await _patientDeviceStamper.StampAsync(models.Boluses, V4Models.DeviceAttributionCategories.Bolus, batchSource: null, ct);

            var calculations = await UpsertTableAsync(_repositories.BolusCalculations, models.BolusCalculations, result, takenOver, TreatmentOf, origin, ct);
            LinkCalculations(models, calculations);
            var boluses = await UpsertTableAsync(_repositories.Boluses, models.Boluses, result, takenOver, TreatmentOf, origin, ct);
            result.UnchangedRecords.AddRange(boluses.SelectMany(b => leftCarbs.GetValueOrDefault(b.LegacyId ?? "")?.Shown ?? []).DistinctBy(c => c.Id));
            await HoldEditedFoodLogsAsync(models, stored.Of<V4Models.CarbIntake>(), result, TreatmentOf, origin, ct);
            var followed = await FollowFoodLabelsAsync(models, stored, ct);
            var carbs = await UpsertTableAsync(_repositories.CarbIntakes, models.CarbIntakes, result, takenOver, TreatmentOf, origin, ct);
            await UpsertTableAsync(_repositories.BGChecks, models.BGChecks, result, takenOver, TreatmentOf, origin, ct);
            await UpsertTableAsync(_repositories.Notes, models.Notes, result, takenOver, TreatmentOf, origin, ct);
            await WriteFoodLinesAsync(carbs, models.FoodLines, result, TreatmentOf, ct);
            await ReplaceFoodLinesAsync(followed, carbs, result, TreatmentOf, origin, ct);
            await SettleFoodLinesAsync(carbs, result, TreatmentOf, ct);
            var splitOff = split.Stored(result.Rejected.ContainsKey);
            await TakeOverSplitCarbsAsync(splitOff);
            await DropAcceptedAsync(t => !WritesAfterFirstDrop(t));
            await DropSplitCarbsAsync(
                [.. splitOff.Where(h => !h.MealInBatch).Select(h => h.Meal)], carbs, stored.Clamped, origin, CancellationToken.None);

            await SettleTempBasalsAsync(models.TempBasals, ct);
            if (models.TempBasals.Count > 0)
                await _patientDeviceStamper.StampAsync(models.TempBasals, V4Models.DeviceAttributionCategories.TempBasal, batchSource: null, ct);
            if (models.DeviceEvents.Count > 0)
                await _patientDeviceStamper.StampDeviceEventsAsync(models.DeviceEvents, batchSource: null, ct);
            var held = await StoredPumpEventsAsync(
                [.. models.DeviceEvents.Where(e => TreatmentOf(e) is not { } index || !result.Rejected.ContainsKey(index))],
                stored.Of<V4Models.DeviceEvent>(), ct);
            var deviceEvents = await FollowingPumpEventsAsync(
                held, () => UpsertTableAsync(_repositories.DeviceEvents, models.DeviceEvents, result, takenOver, TreatmentOf, origin, ct), origin);
            List<RemovedPumpEvents.Uncovered> uncovered = [.. await FollowPumpEventsAsync(held, deviceEvents, origin)];
            try
            {
                await UpsertTableAsync(_repositories.TempBasals, models.TempBasals, result, takenOver, TreatmentOf, origin, ct);

                var sources = new Dictionary<StateSpan, BatchTreatment>(ReferenceEqualityComparer.Instance);
                var arrivals = new Dictionary<int, DateTime>();
                var storedAs = new Dictionary<int, V4Models.DeviceEvent>();
                foreach (var deviceEvent in deviceEvents)
                {
                    if (TreatmentOf(deviceEvent) is { } index)
                        (arrivals[index], storedAs[index]) = (deviceEvent.CreatedAt, deviceEvent);
                }
                // An event the store refused, since a person deleted it, reports nothing.
                var storedIds = deviceEvents.Select(e => LegacyIdCase.Stored(e.LegacyId)).ToHashSet(StringComparer.Ordinal);
                List<(BatchTreatment Treatment, DeviceEventType Type)> suspensions =
                    [.. models.Suspensions.Where(s => !result.Rejected.ContainsKey(s.Treatment.Index)
                        && storedIds.Contains(LegacyIdCase.Stored(s.Treatment.Treatment.Id)))];
                // An event keeps the time and the type a person gave it, whatever its source sends, and the id it was first stored under.
                suspensions =
                [
                    .. suspensions.Select(s => !storedAs.TryGetValue(s.Treatment.Index, out var now)
                            || (now.EventType == s.Type && RecordTime.AtMillisecond(now.Timestamp) == RecordTime.AtMillisecond(s.Treatment.Start)
                                && LegacyIdCase.Stored(now.LegacyId) == LegacyIdCase.Stored(s.Treatment.Treatment.Id))
                            ? s
                            : (Projected(now, s.Treatment.Index, s.Treatment.RewritesItsSpan) with { Edits = s.Treatment.Edits }, now.EventType))
                        .Where(s => V4Models.PumpSuspensionEvents.Types.Contains(s.Item2)),
                ];
                var (spans, freed) = await FoldPumpSuspensionsAsync(suspensions, storedAs, arrivals, storedBy: null, sources, ct);
                uncovered.AddRange(freed);
                foreach (var (treatment, span) in models.Spans.Where(s => !result.Rejected.ContainsKey(s.Treatment.Index)))
                {
                    spans.Open(span);
                    sources[span] = treatment;
                }
                foreach (var (span, source) in sources)
                    result.SpanOwners[span] = source.CorrelationId;

                await spans.WriteAsync(_stateSpanService, result, result.SpanOwners, origin, ct, (span, refusal) =>
                {
                    // The clamp hides the suspension's stored span, which has ended: it stays so, as a re-send that
                    // reads it leaves it.
                    if (refusal is HistoryClampRefusalException && span.Category == StateSpanCategory.PumpMode)
                        return;
                    if (sources.TryGetValue(span, out var source))
                        result.Reject(source.Index, refusal);
                    else
                        ExceptionDispatchInfo.Capture(refusal).Throw();
                },
                (span, category) =>
                {
                    if (sources.TryGetValue(span, out var source))
                        result.KeepSpan(source.Index, category);
                });
            }
            finally
            {
                // The events are written, so the same upload sent again would not find this time.
                await FoldUncoveredAsync(uncovered, origin);
            }

            await DropAcceptedAsync(WritesAfterFirstDrop);
            await DeleteExtendedPartsAsync(
                writing.Where(w => w.Edits && w.Classification.Extended is null && !w.Treatment.UnreadDoses.HasFlag(UnreadDoses.Rate)
                    && !result.Rejected.ContainsKey(w.Index)).Select(w => w.Treatment.Id),
                origin);
            await DeleteCalculationsApartAsync(
                writing.Where(w => !w.Classification.Writes<V4Models.BolusCalculation>() && !result.Rejected.ContainsKey(w.Index))
                    .Select(w => w.Treatment.Id), origin);
            var handedOver = await HandOverTakenRowsAsync(stored, models, result, ct);
            appliedInPart = RemovesNothing ? KeepsAbsent(models, stored, handedOver) : [];
            await WriteSitePlacementsAsync(deviceEvents, writing, result, TreatmentOf, ct);
        }

        await _keys.MarkCarbsKeptForSplitAsync(
            split.Keeping(result.Rejected.ContainsKey).ToDictionary(StringComparer.Ordinal),
            [.. upstreamEdits.Where(e => e.Treatment.Classification.Writes<V4Models.CarbIntake>()).Select(e => e.Treatment.Treatment.Id!)],
            CancellationToken.None);
        await _keys.RecordAppliedAsync(
            [.. upstreamEdits
                .Where(e => !result.Rejected.ContainsKey(e.Treatment.Index)
                    && !(e.Treatment.Treatment.Id is { } id && appliedInPart.Contains(id)))
                .Select(e => new WriteBackSentRecord(
                    e.Treatment.Treatment.Id, null,
                    [
                        SwitchedOffRecords.Types.Count > 0
                            ? WriteBackFingerprint.InPart(WriteBackFingerprint.Of(e.Treatment.Treatment))
                            : WriteBackFingerprint.Of(e.Treatment.Treatment),
                    ],
                    RecordAccepted: e.Edit.RecordAccepted)
                {
                    LeavesOut = SwitchedOffRecords.Types,
                })],
            ct);

        await JoinCopiesAsync(
            writing.Concat(invalid.Invalidating).Where(w => !result.Rejected.ContainsKey(w.Index)).Select(w => w.Treatment), origin, CancellationToken.None);
        LogHeldByAnother(result.HeldByAnother.Skip(heldBefore));
        foreach (var treatment in writing.Where(w => !result.Rejected.ContainsKey(w.Index)))
            SwitchedOffRecords.CountWritten(treatment.Classification.Tables);
        return superseded;
    }

    /// <summary>The meals of <paramref name="writing"/> that Nightscout split, in a pull (<see cref="SplitMeals"/>).</summary>
    private async Task<SplitMeals> ReadSplitMealsAsync(
        IReadOnlyList<BatchTreatment> writing, StoredRows stored, CancellationToken ct)
    {
        if (!ReadFromNightscout || RemovesNothing || SwitchedOffRecords.Types.Contains(typeof(V4Models.CarbIntake)))
            return SplitMeals.None;

        var kinds = stored.Kinds();
        await using var db = await _contexts.CreateAsync(ct);
        return await SplitMeals.ReadAsync(
            db, [.. writing.Select(w => (w.Index, w.Treatment))],
            id => kinds.TryGetValue(id, out var held) && held.Contains(typeof(V4Models.CarbIntake)), ct);
    }

    /// <summary>Moves what a person did to the carbs of a split meal onto the record of its carbs document, before they go.</summary>
    private async Task TakeOverSplitCarbsAsync(IReadOnlyList<SplitMeals.Half> halves)
    {
        if (halves.Count == 0)
            return;

        List<SecondCopy> copies = [.. halves.Select(h => new SecondCopy(LegacyIdCase.Stored(h.Carbs)!, h.Meal))];
        await using var db = await _contexts.CreateAsync(CancellationToken.None);
        await db.ExecuteInTransactionAsync(
            token => StoredCopies.MergeAsync(db, copies, new KeptCorrections(), SwitchedOffRecords.Types, token), detachBeforeEachAttempt: _ => true,
            ct: CancellationToken.None);
    }

    /// <summary>
    /// Removes the carbs of <paramref name="meals"/>, which the batch does not write, now that the record of their
    /// carbs document is among the <paramref name="written"/> ones.
    /// </summary>
    private async Task DropSplitCarbsAsync(
        List<string> meals, IEnumerable<V4Models.CarbIntake> written, bool clamped, WriteOrigin origin, CancellationToken ct)
    {
        if (meals.Count == 0)
            return;

        var drop = new Drop(new() { [typeof(V4Models.CarbIntake)] = meals }, [], SpansRead: true, [])
        {
            KeptRows = new Dictionary<Type, Guid[]> { [typeof(V4Models.CarbIntake)] = [.. written.Select(c => c.Id)] },
        };
        foreach (var meal in meals)
            drop.Causes[meal] = DropCause.UpstreamEdit;
        await DropAbsentAsync(drop, clamped, origin, ct);
    }

    /// <summary>
    /// Takes out of <paramref name="notes"/> each that no row is stored under and whose sync key the note of a
    /// treatment the pull left out holds: an echo, or one unchanged (<see cref="LeftOutTreatments"/>). The upsert would
    /// match that row by the key and put the text under the other treatment's id. Such a note is selected on every sync
    /// that reads it, since it has no row of its own.
    /// </summary>
    /// <remarks>
    /// Notes that different calls of a pull read are not told apart, and the last one written stands. Which of two
    /// documents of one dose counts is the upsert's to decide.
    /// </remarks>
    private async Task LeaveNotesToServedAsync(
        List<V4Models.Note> notes, StoredRows stored, TreatmentDecomposition result, CancellationToken ct)
    {
        var served = LeftOutTreatments.Unchanged.Concat(LeftOutTreatments.Echoes)
            .Where(t => t.IsValid != false && !string.IsNullOrEmpty(t.SyncIdentifier) && t.Id is { Length: > 0 })
            .ToLookup(t => t.SyncIdentifier!, t => t.Id!, StringComparer.Ordinal);
        var unstored = notes
            .Where(n => !string.IsNullOrEmpty(n.SyncIdentifier) && served.Contains(n.SyncIdentifier)
                && stored.KeyOf<V4Models.Note>(n.LegacyId, n.Timestamp) is null)
            .ToList();
        if (unstored.Count == 0)
            return;

        var held = (await _repositories.Notes.GetByLegacyIdsAsync(unstored.SelectMany(n => served[n.SyncIdentifier!]).Distinct(), ct))
            .Select(n => KeyHeldBy(n)).ToHashSet();
        foreach (var note in unstored.Where(n => held.Contains(KeyHeldBy(n))))
        {
            notes.Remove(note);
            result.HeldByAnother.Add(note);
        }
    }

    /// <summary>
    /// Reports the records a batch left out for another that holds their sync key, each once: none is stored under its
    /// id, so a later sync can leave it out again (<see cref="SkippedTreatmentMemo"/>).
    /// </summary>
    private void LogHeldByAnother(IEnumerable<object> records)
    {
        foreach (var byType in records.OfType<V4Models.IV4Record>()
            .Where(r => _skipped.IsFirst(_tenant.TenantId, $"held by another {r.GetType().Name}:{r.LegacyId}"))
            .GroupBy(r => r.GetType().Name))
        {
            Logger.LogInformation(
                "Left {Count} {RecordType} records out of a write: another record holds their sync identifier, which names one record",
                byType.Count(), byType.Key);
        }
    }

    /// <summary>
    /// Writes the <see cref="V4Models.SitePlacement"/> of each stored device event whose treatment sent a
    /// <c>location</c> or an <c>arrow</c>, as <see cref="V4Models.SiteWire.Edit"/> says. A placement is
    /// placed when its event happened, unless the user set that time. An event whose row the batch left
    /// unchanged but whose placement it wrote is reported as updated, so its treatment is announced.
    /// </summary>
    /// <remarks>
    /// Written after the batch's other tables, so a failure here leaves none of them unwritten. A
    /// concurrent upload can place the same event first: the unique live placement refuses the second,
    /// which reads again and applies its edit to the winner's row.
    /// </remarks>
    private async Task WriteSitePlacementsAsync(
        BulkWrite<V4Models.DeviceEvent> deviceEvents, IReadOnlyList<BatchTreatment> writing,
        TreatmentDecomposition result, Func<V4Models.IV4Record, int?> treatmentOf, CancellationToken ct)
    {
        var treatments = writing.ToDictionary(w => w.Index, w => w.Treatment);
        var sent = deviceEvents
            .Select(e => (Event: e, Kind: V4Models.SiteWire.KindPlacedBy(e.EventType),
                Treatment: treatmentOf(e) is { } index ? treatments.GetValueOrDefault(index) : null))
            .Where(s => s.Kind is not null && s.Treatment is { Location: not null } or { Arrow: not null })
            .Select(s => (s.Event, Kind: s.Kind!.Value, Treatment: s.Treatment!))
            .ToList();
        if (sent.Count == 0)
            return;

        var created = deviceEvents.Created.Select(e => e.Id).ToHashSet();
        IReadOnlySet<Guid> touched;
        try
        {
            touched = await EditSitePlacementsAsync(sent, created, ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            touched = await EditSitePlacementsAsync(sent, created, ct);
        }

        foreach (var deviceEvent in deviceEvents.Unchanged.Where(e => touched.Contains(e.Id)))
        {
            result.UnchangedRecords.RemoveAll(r => ReferenceEquals(r, deviceEvent));
            result.UpdatedRecords.Add(deviceEvent);
        }
    }

    /// <summary>
    /// Reads the live placements of the events in <paramref name="sent"/>, applies each treatment's edit
    /// and writes the result. Returns the ids of the events whose placement it wrote.
    /// </summary>
    /// <remarks>
    /// An event this batch <paramref name="created"/> can have taken over a site a person recorded
    /// (<see cref="V4Models.SiteWear"/>). The upload was made without knowing of that site, so naming no zone leaves it
    /// as it is. An upload that names another zone than a site put in before the event means that the site was the one
    /// before it: it is given up again, with the zone the person set, and the event gets one of its own. A site
    /// recorded after the event is the person's word on the same change, and stays.
    /// </remarks>
    private async Task<IReadOnlySet<Guid>> EditSitePlacementsAsync(
        IReadOnlyList<(V4Models.DeviceEvent Event, V4Models.SitePlacementKind Kind, Treatment Treatment)> sent,
        IReadOnlySet<Guid> created, CancellationToken ct)
    {
        var stored = (await _repositories.SitePlacements.GetLiveByDeviceEventIdsAsync([.. sent.Select(s => s.Event.Id)], ct))
            .ToDictionary(p => p.DeviceEventId!.Value);
        var placed = new List<V4Models.SitePlacement>();
        var removed = new List<V4Models.SitePlacement>();
        foreach (var (deviceEvent, kind, treatment) in sent)
        {
            var current = stored.GetValueOrDefault(deviceEvent.Id);
            if (current is { PlacedAtSetByUser: true } && created.Contains(deviceEvent.Id))
            {
                if (current.Timestamp > deviceEvent.Timestamp
                    || V4Models.SiteWire.Edit(null, treatment.Location, treatment.Arrow) is not V4Models.SiteEdit.Place { Site: var named })
                    continue;

                if ((named.BodySite, named.RawBodySite) != (current.BodySite, current.RawBodySite))
                {
                    current.DeviceEventId = null;
                    placed.Add(current);
                    current = null;
                }
                else if ((current.Arrow, current.RawArrow) != (null, null))
                {
                    continue;
                }
            }

            var edit = V4Models.SiteWire.Edit(
                current is null ? null : V4Models.SiteState.Of(current), treatment.Location, treatment.Arrow);
            if (edit is V4Models.SiteEdit.Remove)
            {
                removed.Add(current!);
                continue;
            }

            if (edit is V4Models.SiteEdit.Place { Site: var site } && Placed(deviceEvent, kind, site, current) is { } placement)
                placed.Add(placement);
        }

        await _repositories.SitePlacements.WriteForDeviceEventsAsync(placed, removed, ct);
        return placed.Concat(removed).Select(p => p.DeviceEventId).OfType<Guid>().ToHashSet();
    }

    /// <summary>
    /// <paramref name="current"/>, or a new placement of <paramref name="deviceEvent"/>, at
    /// <paramref name="site"/>; null when <paramref name="current"/> is already there.
    /// </summary>
    private static V4Models.SitePlacement? Placed(
        V4Models.DeviceEvent deviceEvent, V4Models.SitePlacementKind kind, V4Models.SiteState site,
        V4Models.SitePlacement? current)
    {
        var placedAt = current is { PlacedAtSetByUser: true } ? current.Timestamp : deviceEvent.Timestamp;
        if (current is not null && (current.Kind, current.Timestamp, V4Models.SiteState.Of(current)) == (kind, placedAt, site))
            return null;

        var placement = current ?? new V4Models.SitePlacement
        {
            DeviceEventId = deviceEvent.Id,
            PatientDeviceId = deviceEvent.PatientDeviceId,
            DataSource = deviceEvent.DataSource,
            Device = deviceEvent.Device,
            App = deviceEvent.App,
            UtcOffset = deviceEvent.UtcOffset,
            CorrelationId = deviceEvent.CorrelationId,
        };
        (placement.Kind, placement.Timestamp) = (kind, placedAt);
        (placement.BodySite, placement.RawBodySite, placement.Arrow, placement.RawArrow) = site;
        return placement;
    }

    /// <summary>
    /// Sorts the treatments uploaded with <c>isValid: false</c> out of <paramref name="writing"/> by
    /// <see cref="InvalidUploads{TUpload}"/>, each marked as writing nothing. A live treatment, or a
    /// span stored as one, holds an id; versions of a synthetic id that differ in validity are
    /// different records (<see cref="Writing"/>).
    /// </summary>
    private async Task<InvalidUploads<BatchTreatment>> SortInvalidAsync(
        List<BatchTreatment> writing, IReadOnlyList<BatchTreatment> batch, StoredRows stored,
        TreatmentDecomposition result, CancellationToken ct)
    {
        var live = stored.Shown();
        var synthetic = batch.Where(t => HasSyntheticId(t.Treatment)).Select(t => t.Treatment.Id!).ToHashSet(StringComparer.Ordinal);
        var sorted = await InvalidUploads<BatchTreatment>.SortAsync(writing, batch, new InvalidUploadRule<BatchTreatment>(
            t => t.Treatment.Id,
            t => t.Index,
            t => t.Treatment.IsValid,
            (t, valid) => t.Treatment.IsValid = valid,
            t => live.Contains(t.Treatment.Id!) || PartsApartScope.Of(t.Treatment.Id) is not null || stored.SpanKeys.ContainsKey(t.Treatment.Id!),
            t => NamesStoredTreatment(t.Treatment),
            _keys.GetDeletedLegacyIdsAsync,
            synthetic.Contains), ct);
        foreach (var treatment in writing.Where(t => t.Treatment.IsValid == false))
            result.WritesNothing(treatment.Index);
        return sorted;
    }

    /// <summary>
    /// Whether <paramref name="treatment"/>'s id is the client's name for a stored treatment: an
    /// <c>_id</c> or <c>syncIdentifier</c> it sent, or the id reads serve a stored treatment under,
    /// keyed to that treatment's upsert key. A synthetic id is derived from content, which two records
    /// can share, so it names a stored treatment only when the write names it (<see cref="NamedRecordScope"/>).
    /// The carbs split off a meal are named as their meal is.
    /// </summary>
    private static bool NamesStoredTreatment(Treatment treatment) =>
        treatment.Id is not null && (!HasSyntheticId(treatment) || NamedRecordScope.Names(treatment.PreBolusMealId ?? treatment.Id));

    /// <summary>Whether <paramref name="treatment"/>'s id is derived from its content, or from that of the meal its carbs were split off.</summary>
    private static bool HasSyntheticId(Treatment treatment) =>
        treatment.Id is { } id && TreatmentClientId.IsSynthetic(treatment.PreBolusMealId ?? id);

    /// <summary>
    /// Deletes what <see cref="SortInvalidAsync"/> found the client invalidated, and stores the other
    /// invalid uploads as rows already deleted, built as a live write builds them but with no pump
    /// resolved, so a deleted document registers no device. Both are the system's
    /// (<see cref="InvalidUploads{TUpload}"/>). One that cannot be mapped is stored as nothing. An invalidating upload is marked
    /// <see cref="TreatmentDecomposition.Invalidated"/> once its delete commits, so a batch that fails
    /// after it still announces the delete, and one that fails in it announces none. A write that
    /// <see cref="DecomposerBase.RemovesNothing"/> leaves the invalidated treatments as they are.
    /// <para>
    /// An upload takes the carbs keyed apart from an invalidated meal that go with it
    /// (<see cref="MealCarbsOwnership.GoWithTheirBolus(StoredCarbIntake, Guid?, bool)"/>). A pull takes only those its source held:
    /// carbs with a legacy id, of the pulling source, that do not <paramref name="outliveMeal"/>. Write-back may have
    /// sent the carbs with the meal whatever their source, so an upstream edit of a sent meal
    /// (<see cref="UpstreamEditOf"/>) takes carbs of any source that do not, and carbs with no legacy id when the
    /// document holds carbs.
    /// </para>
    /// </summary>
    private async Task SettleInvalidAsync(
        InvalidUploads<BatchTreatment> invalid, IPatientDeviceLinks links, StoredRows stored,
        IReadOnlyDictionary<string, Guid> storedCorrelations, Func<V4Models.CarbIntake, Treatment, Task<bool>> outliveMeal,
        TreatmentDecomposition result, WriteOrigin origin, CancellationToken ct)
    {
        if (invalid.Invalidating.Count > 0 && !RemovesNothing)
        {
            var invalidated = invalid.Invalidating.GroupBy(t => t.Treatment.Id!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Treatment, StringComparer.Ordinal);

            async Task<bool> PullKeepsAsync(string mealId, V4Models.CarbIntake carbs)
            {
                var meal = invalidated[mealId];
                var sentMeal = UpstreamEditOf(meal) is not null;
                if (carbs.LegacyId is not { Length: > 0 } carbsId)
                    return !(sentMeal && meal.Carbs > 0);
                if (invalidated.ContainsKey(carbsId))
                    return false;

                var ofSource = carbs.DataSource is { } source && source == meal.DataSource;
                return !(sentMeal || ofSource) || await outliveMeal(carbs, meal);
            }

            await InvalidateAsync(
                [.. invalidated.Keys], stored, storedCorrelations, origin, ct,
                NightscoutPull.IsUnderWay ? PullKeepsAsync : null);
            foreach (var treatment in invalid.Invalidating)
                result.Invalidate(treatment.Index);
        }

        if (invalid.StoredDeleted.Count == 0)
            return;

        var models = new BatchModels();
        foreach (var treatment in invalid.StoredDeleted)
        {
            try
            {
                Build(treatment, NoPumps, links, stored, storedCorrelations, NoMealCarbs, NoLeftCarbs, models);
            }
            catch (TreatmentMappingException ex)
            {
                Logger.LogDebug(ex, "Stored nothing for invalid treatment {Index}", treatment.Index);
            }
        }

        List<V4Models.IV4Record> records =
        [
            .. models.Boluses, .. models.CarbIntakes, .. models.BGChecks, .. models.Notes,
            .. models.BolusCalculations, .. models.DeviceEvents, .. models.TempBasals,
            .. models.Activations.Select(a => a.Model),
        ];
        List<StateSpan> spans = [.. models.Spans.Select(s => s.Span)];
        if (records.Count == 0 && spans.Count == 0)
            return;

        using (SystemAttributedBatchWrites(_auditContext))
            await _keys.StoreDeletedAsync(records, spans, ct);

        List<Type> written = [.. records.Select(r => r.GetType()).Distinct()];
        if (spans.Count > 0)
            written.Add(typeof(StateSpan));
        await ReportWrittenAsync(written);
    }

    private static readonly IReadOnlyDictionary<string, DeletedBolusGroup> NoDeletedGroups =
        new Dictionary<string, DeletedBolusGroup>();

    private static readonly IReadOnlyDictionary<int, Guid?> NoPumps = new Dictionary<int, Guid?>();

    private static readonly IReadOnlyDictionary<string, MealCarbs> NoMealCarbs = new Dictionary<string, MealCarbs>();

    private static readonly IReadOnlyDictionary<string, LeftCarbs> NoLeftCarbs = new Dictionary<string, LeftCarbs>();

    /// <inheritdoc />
    public async Task<int> InvalidateAsync(
        IReadOnlyCollection<string> legacyIds, WriteOrigin origin, CancellationToken ct = default)
    {
        string[] ids = [.. legacyIds.Distinct(StringComparer.Ordinal)];
        if (ids.Length == 0)
            return 0;

        var stored = await LoadStoredAsync(ids, ct);
        return await InvalidateAsync(ids, stored, stored.CorrelationIds(), origin, ct);
    }

    /// <inheritdoc />
    public async Task<int> TakeBackAsync(
        string legacyId, IReadOnlyCollection<StoredTreatmentRow> sameDose, WriteOrigin origin, CancellationToken ct = default)
    {
        var stored = await LoadStoredAsync([legacyId], ct);
        return await InvalidateAsync([legacyId], stored, stored.CorrelationIds(), origin, ct, asWriter: true, rows: sameDose);
    }

    /// <summary>
    /// Deletes the live treatments under <paramref name="legacyIds"/>, which their client re-sent with
    /// <c>isValid: false</c>, with their state spans and a meal's carbs keyed apart from its bolus, in
    /// one transaction. The delete is the system's unless <paramref name="asWriter"/>, so an upload of the id without
    /// <c>isValid</c> brings the treatment back. It takes only the client's rows: a copy another source reported of the
    /// same dose is promoted in place of a deleted primary (<see cref="DuplicateDelete.PromoteSurvivor"/>),
    /// since that source still reports the dose as given. Of the carbs keyed apart, a pull's
    /// <paramref name="keepsCarbs"/> names those that stay, by the meal's legacy id, and is asked before anything is
    /// deleted. Without it those that do not go with their bolus stay (<see cref="MealCarbsOwnership.GoWithTheirBolus(StoredCarbIntake, Guid?, bool)"/>).
    /// </summary>
    private async Task<int> InvalidateAsync(
        string[] legacyIds, StoredRows stored, IReadOnlyDictionary<string, Guid> storedCorrelations,
        WriteOrigin origin, CancellationToken ct, Func<string, V4Models.CarbIntake, Task<bool>>? keepsCarbs = null,
        bool asWriter = false, IReadOnlyCollection<StoredTreatmentRow>? rows = null)
    {
        var sender = _auditContext.WriterGrantId;
        var mealCarbs = await LoadMealCarbsAsync(
            legacyIds, sentWithoutCarbs: new HashSet<string>(), stored, storedCorrelations, ct,
            among: keepsCarbs is null ? (carbs, ofBolusWriter) => carbs.GoWithTheirBolus(sender, ofBolusWriter) : null);
        List<Guid> keyedApart = [.. legacyIds.Select(id => PartsApartScope.Of(id)?.Carbs?.Id).OfType<Guid>()];
        foreach (var (meal, carbs) in mealCarbs)
        {
            if (carbs.Record.LegacyId != meal && (keepsCarbs is null || !await keepsCarbs(meal, carbs.Record)))
                keyedApart.Add(carbs.Record.Id);
        }

        var extended = await ExtendedPartsThatGoAsync(legacyIds, ct);
        var parts = extended.Select(ExtendedPartScope.Of).OfType<V4Models.TempBasal>().DistinctBy(p => p.Id)
            .Select(p => new StoredTreatmentRow(typeof(V4Models.TempBasal), p.Id))
            .Concat(legacyIds.Select(id => PartsApartScope.Of(id)?.OwnCalculation).OfType<V4Models.BolusCalculation>()
                .Select(c => new StoredTreatmentRow(typeof(V4Models.BolusCalculation), c.Id)));
        using (asWriter ? null : SystemAttributedBatchWrites(_auditContext))
        {
            return await DeleteByLegacyIdsAsync(
                legacyIds, origin, ct, DuplicateDelete.PromoteSurvivor, [.. keyedApart], withSpans: true, [.. rows ?? [], .. parts]);
        }
    }

    /// <summary>
    /// Those of <paramref name="ids"/> whose extended part (<see cref="ExtendedPartScope"/>) goes when the treatment is
    /// taken back: one of the writer of its dose or of the caller, as for carbs (<see cref="MealCarbsOwnership"/>), or
    /// one of carbs named apart, which it was sent with.
    /// </summary>
    private async Task<IReadOnlyList<string>> ExtendedPartsThatGoAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var go = new List<string>();
        foreach (var id in ids)
        {
            if (ExtendedPartScope.Of(id) is not { CorrelationId: { } group } part)
                continue;
            if (PartsApartScope.Of(id) is not null)
            {
                go.Add(id);
                continue;
            }

            Guid? writer;
            await using (var db = await _contexts.CreateAsync(ct))
                writer = await db.TempBasals.Where(t => t.Id == part.Id).Select(t => t.WriterGrantId).FirstOrDefaultAsync(ct);
            var doses = (await _repositories.Boluses.GetGroupBolusesAsync([group], ct))
                .Where(b => b.LegacyId == id).Select(b => (b.WriterGrantId, b.DataSource))
                .Concat((await _repositories.CarbIntakes.GetGroupCarbsAsync([group], ct))
                    .Where(c => c.Record.LegacyId == id).Select(c => (c.WriterGrantId, c.Record.DataSource)));
            var ofDoseWriter = doses.Any(d => d.WriterGrantId == writer && (writer is not null || d.DataSource == part.DataSource));
            if (MealCarbsOwnership.GoWithTheirBolus(writer, _auditContext.WriterGrantId, ofDoseWriter))
                go.Add(id);
        }

        return go;
    }

    /// <summary>
    /// Deletes the extended part each of <paramref name="ids"/> reaches under another legacy id
    /// (<see cref="ExtendedPartScope"/>). The treatment is written by then, so a cancelled request still deletes them.
    /// </summary>
    private Task DeleteExtendedPartsAsync(IEnumerable<string?> ids, WriteOrigin origin) =>
        DeletePartsAsync(ids.Select(id => ExtendedPartScope.Of(id)?.Id), id => _repositories.TempBasals.DeleteAsync(id, origin, CancellationToken.None));

    /// <summary><see cref="DeleteExtendedPartsAsync"/> for the calculation each of <paramref name="ids"/> names apart (<see cref="PartsApartScope"/>).</summary>
    private Task DeleteCalculationsApartAsync(IEnumerable<string?> ids, WriteOrigin origin) =>
        DeletePartsAsync(
            ids.Select(id => PartsApartScope.Of(id)?.OwnCalculation?.Id), id => _repositories.BolusCalculations.DeleteAsync(id, origin, CancellationToken.None));

    private static async Task DeletePartsAsync(IEnumerable<Guid?> parts, Func<Guid, Task> delete)
    {
        foreach (var part in parts.OfType<Guid>().Distinct())
        {
            try
            {
                await delete(part);
            }
            catch (KeyNotFoundException)
            {
                // A concurrent delete took it.
            }
        }
    }

    /// <summary>A treatment of a batch, with the classification and the correlation id its records are written under.</summary>
    private sealed record BatchTreatment(int Index, Treatment Treatment, TreatmentClassification Classification, Guid CorrelationId)
    {
        public DateTime Start => Treatment.Mills.ToUtcDateTime();

        /// <summary>
        /// The source a span of this treatment with no stored row takes, set by <see cref="Build"/> or, for a
        /// stored event folded again, the one it holds.
        /// </summary>
        public string? AddedSpanSource { get; set; }

        /// <summary>Whether the treatment is written as an edit, which never claims a stored part.</summary>
        public bool Edits { get; init; }

        /// <summary>
        /// Whether a suspend writes its open span again. Not one a connector sends: it sends the same events at every
        /// sync, which would undo what a person wrote on the span, and <see cref="MovePumpSuspensionsAsync"/> or, for a
        /// pull from Nightscout, <see cref="RemovedPumpEvents.MoveAsync"/> moves it.
        /// </summary>
        public bool RewritesItsSpan { get; init; } = true;
    }

    /// <summary>The models a batch builds, before any is written.</summary>
    private sealed class BatchModels
    {
        public List<V4Models.Bolus> Boluses { get; } = [];
        public List<V4Models.CarbIntake> CarbIntakes { get; } = [];
        public List<V4Models.BGCheck> BGChecks { get; } = [];
        public List<V4Models.Note> Notes { get; } = [];
        public List<V4Models.BolusCalculation> BolusCalculations { get; } = [];
        public List<V4Models.DeviceEvent> DeviceEvents { get; } = [];
        public List<V4Models.TempBasal> TempBasals { get; } = [];
        public List<(BatchTreatment Treatment, V4Models.ProfileActivation Model)> Activations { get; } = [];
        public List<(BatchTreatment Treatment, StateSpan Span)> Spans { get; } = [];
        public List<(BatchTreatment Treatment, DeviceEventType Type)> Suspensions { get; } = [];

        /// <summary>The treatments whose carbs keep their food as a line, by the group their carb intake is written under.</summary>
        public Dictionary<Guid, Treatment> FoodLines { get; } = [];

        /// <summary>The legacy ids whose bolus is linked to the calculation written beside it.</summary>
        public HashSet<string> CalculationLinks { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The meal carbs stored under a legacy id of their own beside a bolus whose treatment no longer carries carbs, by the
        /// bolus's legacy id.
        /// </summary>
        public Dictionary<string, V4Models.CarbIntake> AbsentMealCarbs { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The meal carbs stored with no legacy id beside a bolus whose treatment no longer carries
        /// carbs, by the bolus's legacy id.
        /// </summary>
        public Dictionary<string, V4Models.CarbIntake> AbsentUnkeyedMealCarbs { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The batch's carbs of a meal whose stored carbs are not under its bolus's legacy id, with the row they are
        /// written onto (<see cref="ICarbIntakeRepository.UpdateMealHalvesAsync"/>): those the caller's history clamp
        /// hides, and those with no legacy id of another writer, which stay without one
        /// (<see cref="MealCarbsOwnership"/>).
        /// </summary>
        public List<(StoredCarbIntake Stored, V4Models.CarbIntake Sent)> MealCarbsByRow { get; } = [];

        /// <summary>
        /// The meals, by legacy id, whose carbs a later treatment of the batch takes back by their own id, so the meal
        /// writes none.
        /// </summary>
        public HashSet<string> CarbsTakenBack { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Meal carbs stored with no legacy id beside a bolus the batch updates, keyed to the bolus's
        /// legacy id so the batch's carbs update them in place.
        /// </summary>
        public List<V4Models.CarbIntake> UnkeyedMealCarbs { get; } = [];

        public List<BatchTreatment> Classified { get; } = [];

        /// <summary>
        /// The parts written with a sync key no row the caller's history clamp shows holds, by model and legacy id
        /// (a span by <see cref="StateSpan"/>, with its source alone), which the batch answers with the key the
        /// upload sent (<see cref="SentKeyAnswer"/>).
        /// </summary>
        public Dictionary<(Type Model, string LegacyId), HiddenKey> HiddenKeys { get; } = [];
    }

    /// <summary>
    /// The sync key a part was <paramref name="Written"/> with, as the part holds it, read from a hidden row, and the
    /// one the upload <paramref name="Sent"/>. A part of a table that keeps no sync identifier holds the hidden
    /// row's source alone.
    /// </summary>
    private readonly record struct HiddenKey(
        (string? DataSource, string? SyncIdentifier) Written, (string? DataSource, string? SyncIdentifier) Sent);

    /// <summary>
    /// Puts the key the upload sent back on each record of <paramref name="result"/> written with a key of
    /// <see cref="BatchModels.HiddenKeys"/>, when disposed, whether the batch committed or threw. The answer
    /// and the treatment announcement (<see cref="LegacyTreatmentStore.SourceOf"/>) read those records, and a
    /// hidden row's key is the writer's only to decide the key its parts are stored under. The live broadcast
    /// a repository sends of an inserted row is not covered: a history-clamped credential receives none
    /// (<see cref="Hubs.HubAuthorization.MayReceiveCategory"/>).
    /// </summary>
    private sealed class SentKeyAnswer(TreatmentDecomposition result, BatchModels models) : IDisposable
    {
        public void Dispose()
        {
            foreach (var record in result.StoredRecords)
            {
                switch (record)
                {
                    case StateSpan { OriginalId: { } id } span
                        when models.HiddenKeys.TryGetValue((typeof(StateSpan), id), out var spanKey)
                            && span.Source == StateSpan.StoredSource(spanKey.Written.DataSource):
                        span.Source = spanKey.Sent.DataSource;
                        break;
                    case V4Models.IV4Record { LegacyId: { } id } part
                        when models.HiddenKeys.TryGetValue((part.GetType(), id), out var key)
                            && KeyHeldBy(part) == key.Written:
                        SetKey(part, key.Sent);
                        break;
                }
            }
        }
    }

    /// <summary>The sync key <paramref name="model"/> holds, with no sync identifier for a table that keeps none.</summary>
    private static (string? DataSource, string? SyncIdentifier) KeyHeldBy(V4Models.IV4Record model) =>
        (model.DataSource, (model as V4Models.ISyncIdentified)?.SyncIdentifier);

    /// <summary>As <see cref="KeyHeldBy"/>, with none for an activation whose source is withheld from the caller.</summary>
    private static (string? DataSource, string? SyncIdentifier) ShownKeyOf(V4Models.IV4Record model) =>
        model is V4Models.ProfileActivation { SourceWithheld: true } ? default : KeyHeldBy(model);

    private static void SetKey(V4Models.IV4Record model, (string? DataSource, string? SyncIdentifier) key)
    {
        model.DataSource = key.DataSource;
        if (model is V4Models.ISyncIdentified keyed)
            keyed.SyncIdentifier = key.SyncIdentifier;
    }

    /// <summary>
    /// The treatments of the batch that write: per legacy id the last version that writes anything,
    /// and every treatment with no legacy id. One that Nocturne does not store writes nothing and keeps
    /// nothing from being written, and so does one of <paramref name="deletedByUser"/>
    /// (<see cref="IDecomposedTreatmentKeys.GetDeletedAfterReplacedAsync"/>), or one settled onto the content id of a record the user
    /// deleted (<see cref="SettleIdentitiesAsync"/>): both are skipped as a user delete. An upstream edit
    /// of a record write-back sent that Nocturne does not store is kept: its record loses every row
    /// (<see cref="DropAbsentAsync"/>), unless the write <see cref="DecomposerBase.RemovesNothing"/>. So is a stored
    /// treatment with nothing but an unread dose, which loses its other parts, and a stored one read from Nightscout
    /// with <c>isValid: false</c>, which is deleted (<see cref="SortInvalidAsync"/>). A bolus or carbs under a temp
    /// basal's legacy id writes nothing
    /// while the temp basal is in force, whether it is stored or an earlier version in the batch, unless it is one of
    /// <paramref name="replaceable"/> (<see cref="ReplaceableTempBasalsAsync"/>); a
    /// version that replaces it (a note) ends that, as it does when the versions are sent one at a time:
    /// an AAPS that read a temp basal served with insulin holds it as a bolus under the temp basal's
    /// identifier (see <see cref="Treatment.Insulin"/>) and edits it as one, and writing that edit would
    /// put a bolus beside every temp basal it touches. The extended part of a Combo Bolus is no such temp basal. Under a synthetic id an upload with
    /// <c>isValid: false</c> and a valid one are different records with the same content, so neither
    /// replaces the other: an invalid one after a valid one writes nothing, and one before it is sorted
    /// on its own, under a correlation of its own, as if sent alone first (<see cref="SortInvalidAsync"/>).
    /// </summary>
    /// <returns>Those treatments, and the indices of the earlier versions each stands for, by its own index.</returns>
    private (List<BatchTreatment> LastVersions, IReadOnlyDictionary<int, IReadOnlyList<int>> Superseded) Writing(
        IReadOnlyList<BatchTreatment> batch, StoredRows stored, IReadOnlySet<Treatment> echoes,
        IReadOnlySet<string> replaceable, IReadOnlySet<string> deletedByUser, TreatmentDecomposition result)
    {
        var kinds = stored.Kinds();
        var heldByTempBasal = kinds
            .Where(k => k.Value.Contains(typeof(V4Models.TempBasal)) && !replaceable.Contains(k.Key))
            .Select(k => k.Key)
            .Except(stored.Group.Where(r => r.IsExtendedBolus).Select(r => r.LegacyId))
            .ToHashSet(StringComparer.Ordinal);
        var last = new Dictionary<string, BatchTreatment>(StringComparer.Ordinal);
        var writing = new List<BatchTreatment>();
        var superseded = new Dictionary<int, IReadOnlyList<int>>();
        var skipped = new SkippedTreatments();
        foreach (var treatment in batch)
        {
            if (echoes.Contains(treatment.Treatment))
            {
                result.WritesNothing(treatment.Index);
                continue;
            }

            var c = treatment.Classification;
            var mayLoseParts = UpstreamEditOf(treatment.Treatment) is not null
                || (c.Keeps.Count > 0 && treatment.Treatment.Id is { } key && kinds.ContainsKey(key))
                || (ReadFromNightscout && treatment.Treatment is { IsValid: false, Id: { } invalid }
                    && (kinds.ContainsKey(invalid) || stored.HoldsSpan(invalid)));
            if (c.ProducesNothing && (RemovesNothing || !mayLoseParts))
            {
                result.WritesNothing(treatment.Index);
                if (c.LeavesOut)
                    continue;
                skipped.Add(treatment.Treatment, c);
                if (ReadFromNightscout && treatment.Treatment.Id is { Length: > 0 } reported)
                    _skipped.IsFirst(_tenant.TenantId, reported);
                // An uploader does not send it again, so its owner is shown what was not stored.
                else if (!ReadFromNightscout && treatment.Treatment.UnreadDoses != UnreadDoses.None)
                    result.Reject(treatment.Index, new TreatmentMappingException(new JsonException("The dose is not a number.")));
                continue;
            }

            if (treatment.Treatment.Id is not { } id)
            {
                writing.Add(treatment);
                continue;
            }

            var settled = _deletedByUser.TryGetValue(treatment.Treatment, out var deleted) && deleted.Id == id;
            if (settled || (treatment.Treatment.IsValid != false && deletedByUser.Contains(id)))
            {
                result.SkippedDeleted += settled ? deleted!.Tombstones : 1;
                result.WritesNothing(treatment.Index);
                continue;
            }

            if (HasSyntheticId(treatment.Treatment) && last.TryGetValue(id, out var kept)
                && (kept.Treatment.IsValid == false) != (treatment.Treatment.IsValid == false))
            {
                if (treatment.Treatment.IsValid == false)
                {
                    result.WritesNothing(treatment.Index);
                    continue;
                }

                writing.Add(kept with { CorrelationId = Guid.CreateVersion7() });
                last.Remove(id);
            }

            if (WritesDoseAlone(c) && heldByTempBasal.Contains(id))
            {
                Logger.LogWarning(
                    "Refused to write a {EventType} under temp basal {LegacyId}",
                    treatment.Treatment.EventType, id);
                result.SkippedUnsupported++;
                result.WritesNothing(treatment.Index);
                continue;
            }

            if (last.TryGetValue(id, out var before))
                superseded[treatment.Index] = [.. superseded.GetValueOrDefault(before.Index, []), before.Index];
            last[id] = treatment;
            if (c.Writes<V4Models.TempBasal>() && c.Extended is null)
                heldByTempBasal.Add(id);
            else if (!c.Keeps.Contains(typeof(V4Models.TempBasal)))
                heldByTempBasal.Remove(id);
        }

        skipped.Log(Logger);
        result.SkippedUnsupported += skipped.Unsupported;
        result.SkippedEmptyDoses += skipped.EmptyDoses;
        result.SkippedUnreadDoses += skipped.Unread;
        return ([.. writing.Concat(last.Values).OrderBy(t => t.Index)], superseded);
    }

    /// <summary>
    /// Classifies <paramref name="treatments"/>, and marks each whose insulin or carbs are a dose sent with a temp basal, a
    /// fingerstick or another event (<see cref="Treatment.HasDoseBeside"/>). The document of such an upload can hold one
    /// half of the dose alone, which must not be taken for one the event type has no place for, or for what a temp basal
    /// delivered. What is stored under the id says so, with what an earlier version in the batch leaves there, and so does
    /// the part of it that a person deleted: the event beside a dose they kept, or the bolus of a temp basal. So does an event
    /// that a person made another record.
    /// </summary>
    private async Task<List<TreatmentClassification>> ClassifyAsync(
        IReadOnlyList<Treatment> treatments, StoredRows stored, IReadOnlySet<Treatment> echoes, CancellationToken ct)
    {
        var kinds = stored.Kinds();
        var extended = stored.Group.Where(r => r.IsExtendedBolus).Select(r => r.LegacyId).ToHashSet(StringComparer.Ordinal);
        var asked = new List<(Treatment Treatment, Type Model)>();
        var classifications = Classify((treatment, _) => ClassifyTreatment(treatment));

        asked.AddRange(treatments.Where(t => t is { Id: not null, DeliveryIsFromInsulin: true }).Select(t => (t, typeof(V4Models.Bolus))));
        var marked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in asked.ToLookup(t => t.Model, t => t.Treatment))
        {
            string[] asks = [.. group.Select(t => t.Id!).Distinct(StringComparer.Ordinal)];
            var held = await HeldAsync(group.Key, asks, ct);
            // The stored rows leave out a live span that the caller's history clamp hides.
            var ids = (stored.Clamped && group.Key == typeof(StateSpan) ? held.Held : held.DeletedByUser).ToHashSet(StringComparer.Ordinal);
            // A person can have made the event another record, which the upload leaves as it is.
            if (group.Key == typeof(StateSpan))
                ids.UnionWith((await new StateSpanLegacyKeys(_contexts, NoTreatmentSpanCategories).GetHeldLegacyIdsAsync(asks, ct)).Held);
            foreach (var treatment in group.Where(t => ids.Contains(t.Id!)))
            {
                Mark(treatment);
                marked.Add(treatment.Id!);
            }
        }

        if (marked.Count == 0)
            return classifications;

        return Classify((treatment, index) =>
            treatment.Id is { } id && marked.Contains(id) ? ClassifyTreatment(treatment) : classifications[index]);

        List<TreatmentClassification> Classify(Func<Treatment, int, TreatmentClassification> classify)
        {
            var left = new Dictionary<string, HashSet<Type>>(StringComparer.Ordinal);
            var classified = new List<TreatmentClassification>(treatments.Count);
            foreach (var treatment in treatments)
            {
                var held = treatment.Id is { } id ? left.GetValueOrDefault(id) ?? StoredUnderId(id) : [];
                if (held.Overlaps(DoseModels) && (held.Overlaps(EventModels) || held.Contains(typeof(StateSpan))))
                    Mark(treatment);
                var c = classify(treatment, classified.Count);
                c = WithoutCarbsOfCalculation(treatment, c, held);
                classified.Add(c);
                // As Writing has it: these write nothing, so the next version still finds what was there.
                if (treatment.Id is not { } written || c.ProducesNothing || echoes.Contains(treatment)
                    || (held.Contains(typeof(V4Models.TempBasal)) && WritesDoseAlone(c)))
                    continue;

                if (!treatment.HasDoseBeside && EventOf(c) is { } sent
                    && (treatment.Insulin is > 0 || TreatmentFallbackKey.HoldsFood(treatment))
                    && held.Intersect(DoseModels).Except(c.Tables).Except(c.Keeps).Any())
                    asked.Add((treatment, sent));
                left[written] = treatment.IsValid == false || c.Extended is not null
                    ? []
                    : [.. c.Tables, .. held.Intersect(c.Keeps), .. c.WritesSpan ? [typeof(StateSpan)] : Type.EmptyTypes];
            }

            return classified;
        }

        // The extended part of a Combo Bolus is no event, and its dose none that was sent with one.
        HashSet<Type> StoredUnderId(string id) =>
            extended.Contains(id) ? []
                : [.. kinds.GetValueOrDefault(id) ?? [], .. stored.SpanKeys.ContainsKey(id) ? [typeof(StateSpan)] : Type.EmptyTypes];

        static void Mark(Treatment treatment)
        {
            treatment.HasDoseBeside = true;
            UnreadDoseFields.MarkRateBesideDose(treatment);
        }
    }

    /// <summary>
    /// <paramref name="c"/> without the carbs of a wizard that has no insulin, when its calculation is among
    /// <paramref name="held"/> and left as it is: it holds them, and they would be stored twice.
    /// </summary>
    private static TreatmentClassification WithoutCarbsOfCalculation(
        Treatment treatment, TreatmentClassification c, IReadOnlySet<Type> held) =>
        TreatmentTypes.Is(treatment.EventType, TreatmentTypes.BolusWizard) && c.Writes<V4Models.CarbIntake>() && !c.Writes<V4Models.Bolus>()
            && c.Keeps.Contains(typeof(V4Models.BolusCalculation))
            && held.Contains(typeof(V4Models.BolusCalculation)) && !held.Contains(typeof(V4Models.CarbIntake))
            ? c with { Tables = c.Tables.Where(table => table != typeof(V4Models.CarbIntake)).ToHashSet() }
            : c;

    private static readonly IReadOnlyList<string> NoTreatmentSpanCategories =
        [.. Enum.GetNames<StateSpanCategory>().Except(DecomposedTreatmentKeys.TreatmentSpanCategories)];

    /// <summary>The ids among <paramref name="legacyIds"/> that <paramref name="model"/>'s table, or a treatment span, holds.</summary>
    private Task<HeldLegacyIds> HeldAsync(Type model, IReadOnlyCollection<string> legacyIds, CancellationToken ct) =>
        model == typeof(StateSpan)
            ? new StateSpanLegacyKeys(_contexts, DecomposedTreatmentKeys.TreatmentSpanCategories).GetHeldLegacyIdsAsync(legacyIds, ct)
            : LegacyTreatmentTables.ByCorrelationPrecedence.First(table => table.Model == model).Records
                .GetHeldLegacyIdsAsync(_repositories, legacyIds, ct);

    /// <summary>The model of the event a treatment writes, which a dose can be sent with, or null for one that writes none.</summary>
    private static Type? EventOf(TreatmentClassification classification) =>
        classification.Extended is not null ? null
            : classification.WritesSpan ? typeof(StateSpan)
            : EventModels.FirstOrDefault(classification.Tables.Contains);

    private static readonly Type[] EventModels =
        [typeof(V4Models.TempBasal), typeof(V4Models.BGCheck), typeof(V4Models.DeviceEvent), typeof(V4Models.ProfileActivation)];

    /// <summary>Whether a treatment writes a bolus or carbs and is not itself the temp basal they were sent with.</summary>
    private static bool WritesDoseAlone(TreatmentClassification classification) =>
        (classification.Writes<V4Models.Bolus>() || classification.Writes<V4Models.CarbIntake>())
        && !(classification.Writes<V4Models.TempBasal>() && classification.Extended is null);

    /// <summary>The treatments a write leaves out because Nocturne stores nothing of them, reported once per batch.</summary>
    private sealed class SkippedTreatments
    {
        private readonly HashSet<string> _eventTypes = new(StringComparer.Ordinal);

        public int Unsupported { get; private set; }
        public int EmptyDoses { get; private set; }
        public int Unread { get; private set; }

        public void Add(Treatment treatment, TreatmentClassification classification)
        {
            if (treatment.UnreadDoses != UnreadDoses.None)
            {
                Unread++;
            }
            else if (classification.IsEmptyDose)
            {
                EmptyDoses++;
            }
            else
            {
                Unsupported++;
                _eventTypes.Add(treatment.EventType ?? "(none)");
            }
        }

        public void Log(ILogger logger)
        {
            if (Unsupported > 0)
                logger.LogWarning(
                    "Skipped {Count} treatments whose event type Nocturne does not store: {EventTypes}",
                    Unsupported, string.Join(", ", _eventTypes));
            if (EmptyDoses > 0)
                logger.LogInformation("Skipped {Count} doses from Nightscout that name no insulin and no carbs", EmptyDoses);
            if (Unread > 0)
                logger.LogWarning("Skipped {Count} treatments from Nightscout whose dose could not be read", Unread);
        }
    }

    /// <summary>
    /// The legacy ids whose stored temp basal a dose this pull reads may replace: Nightscout changed the temp basal to
    /// a dose that could not be read, and it was kept only for that (<see cref="StoredFingerprint.KeptForUnread"/>).
    /// Those this batch changes so are marked first, so a later version is told from a bolus sent straight over a temp
    /// basal, which <see cref="Writing"/> refuses. It queries only when the pull sends a dose under a temp basal's id.
    /// </summary>
    private async Task<IReadOnlySet<string>> ReplaceableTempBasalsAsync(
        IReadOnlyList<BatchTreatment> batch, StoredRows stored, IReadOnlySet<Treatment> echoes, CancellationToken ct)
    {
        if (!NightscoutPull.IsUnderWay)
            return new HashSet<string>();

        var kinds = stored.Kinds();
        var doses = batch
            .Where(t => t.Treatment.Id is { } id && !echoes.Contains(t.Treatment)
                && kinds.TryGetValue(id, out var held) && held.Contains(typeof(V4Models.TempBasal))
                && (LeavesTempBasalUnread(t.Treatment)
                    || t.Classification.Writes<V4Models.Bolus>() || t.Classification.Writes<V4Models.CarbIntake>()))
            .ToList();
        if (doses.Count == 0)
            return new HashSet<string>();

        var unread = doses.Where(t => LeavesTempBasalUnread(t.Treatment)).Select(t => t.Treatment.Id!).ToHashSet(StringComparer.Ordinal);
        if (unread.Count > 0)
            await _keys.MarkTempBasalsKeptForUnreadAsync(unread, ct);
        return await _keys.GetTempBasalsKeptForUnreadAsync(
            doses.Select(t => t.Treatment.Id!).ToHashSet(StringComparer.Ordinal), ct);
    }

    /// <summary>Whether <paramref name="treatment"/> is no temp basal and holds insulin that could not be read.</summary>
    private static bool LeavesTempBasalUnread(Treatment treatment) =>
        treatment.UnreadDoses.HasFlag(UnreadDoses.Insulin) && !TreatmentTypes.IsTempBasal(treatment.EventType);

    /// <summary>
    /// The live rows stored under the batch's legacy ids, one query per table, the span keys among them,
    /// and the rows of the groups they are in, which hold the rows the caller's history clamp hides too
    /// (<see cref="IDecomposedTreatmentKeys.GetStoredGroupRowsAsync"/>). <c>ClampedAt</c> is the time that
    /// clamp's window ends at, null when it does not limit the caller; when it does, the rest may leave rows out. A part
    /// written before the window takes its sync key from the group rows (<see cref="KeyOf{TRecord}"/>,
    /// <see cref="SyncKeyOfAddedPart"/>), as an unclamped writer's part would: the window only moves forward, so
    /// the writer never reads it. A part the writer can read takes the key of a row the clamp shows only.
    /// </summary>
    private sealed record StoredRows(
        IReadOnlyDictionary<Type, IReadOnlyList<V4Models.IV4Record>> Records,
        IReadOnlyList<StoredGroupRow> Group,
        DateTime? ClampedAt,
        IReadOnlyDictionary<string, List<(string Category, string? Source)>> SpanRows)
    {
        /// <summary>Whether the caller's history clamp limits it.</summary>
        public bool Clamped => ClampedAt is not null;

        /// <summary>
        /// Whether the caller's history clamp shows a part written with <paramref name="recency"/> in the column the
        /// clamp reads: its time, or for a span or a profile activation its end, null while it runs.
        /// </summary>
        private bool ClampShows(DateTime? recency) => ClampedAt is { } now && HistoryClamp.Shows(recency, now);

        /// <summary>
        /// Whether writing <paramref name="written"/> would move a row the caller's history clamp hides into the
        /// window: a row of a table it writes, or the meal carbs keyed apart that its carbs are written onto. A
        /// stored profile activation the clamp hides stays as stored (<see cref="WriteActivationsAsync"/>), and the
        /// span store judges its spans, whose ends it settles.
        /// </summary>
        public bool MovesHiddenRow(BatchTreatment written, IReadOnlyDictionary<string, MealCarbs> mealCarbs)
        {
            if (written.Treatment.Id is not { } id || !ClampShows(written.Start))
                return false;

            bool ShowsRow(Type model) => Records.GetValueOrDefault(model, []).Any(r => r.LegacyId == id);
            return Group.Any(r => r.LegacyId == id && r.Model != typeof(V4Models.ProfileActivation)
                    && written.Classification.Tables.Contains(r.Model) && !ShowsRow(r.Model))
                || (written.Classification.Writes<V4Models.CarbIntake>() && !ShowsRow(typeof(V4Models.CarbIntake))
                    && mealCarbs.GetValueOrDefault(id) is { Hidden: true });
        }

        /// <summary>
        /// The carbs stored for each meal the batch writes, by the meal's legacy id, under whatever legacy id they
        /// hold (<see cref="LoadMealCarbsAsync"/>).
        /// </summary>
        public IReadOnlyDictionary<string, V4Models.CarbIntake> MealCarbs { get; init; } =
            new Dictionary<string, V4Models.CarbIntake>();

        /// <summary>
        /// The rows of what the pull still serves and the batch does not write, of the tables the batch deletes from
        /// (<see cref="LoadServedAsync"/>).
        /// </summary>
        public IReadOnlyDictionary<Type, IReadOnlyList<V4Models.IV4Record>> Served { get; init; } =
            new Dictionary<Type, IReadOnlyList<V4Models.IV4Record>>();

        /// <summary>
        /// The copies of what the batch re-types that the source still holds (<see cref="AskForCopiesAsync"/>), by
        /// model, <see cref="StateSpan"/> for a treatment span.
        /// </summary>
        public IReadOnlyDictionary<Type, List<Guid>> ServedCopies { get; init; } = new Dictionary<Type, List<Guid>>();

        /// <summary>The legacy ids of the treatment spans the pull still serves and the batch does not write.</summary>
        public IReadOnlyCollection<string> ServedSpans { get; init; } = [];

        /// <summary>The rows <see cref="HeldForAnotherRecord"/> found, which are no siblings of a part added under their legacy id.</summary>
        public IReadOnlySet<(Type Model, string LegacyId)> OfAnother { get; init; } =
            new HashSet<(Type Model, string LegacyId)>();

        /// <summary>The categories of the live treatment spans stored under each legacy id.</summary>
        public IReadOnlyDictionary<string, HashSet<string>> SpanKeys { get; } =
            SpanRows.ToDictionary(s => s.Key, s => s.Value.Select(r => r.Category).ToHashSet(), StringComparer.Ordinal);

        /// <summary>
        /// The sync key a part added to the treatment stored under <paramref name="legacyId"/> takes
        /// (<see cref="StoredDataSourceExtensions.SyncKeyOfAddedPart"/>). The stored siblings are read table by table
        /// in <see cref="LegacyTreatmentTables.CorrelationRank"/> order, the one that names the group's
        /// correlation id, then its state span, so which sibling decides does not depend on the
        /// order a read returned the tables' rows in. A sibling the caller's history clamp hides counts only for
        /// a part whose <paramref name="recency"/> is before the window; a span it hides is not read.
        /// </summary>
        public (string? DataSource, string? SyncIdentifier)? SyncKeyOfAddedPart(
            string? legacyId, DateTime? recency, string? uploadedSource, bool edit) =>
            ClampShows(recency) ? SyncKeyOfAddedPartFromShownRows(legacyId, uploadedSource, edit) : SyncKeyOfAddedPartAmong(
                Group.Select(r => (r.Model, (string?)r.LegacyId, r.DataSource, r.SyncIdentifier)), legacyId, uploadedSource, edit);

        /// <summary>As <see cref="SyncKeyOfAddedPart"/>, from the rows the caller's history clamp shows only.</summary>
        public (string? DataSource, string? SyncIdentifier)? SyncKeyOfAddedPartFromShownRows(
            string? legacyId, string? uploadedSource, bool edit) =>
            SyncKeyOfAddedPartAmong(
                Records.SelectMany(table => table.Value.Select(r => (table.Key, r.LegacyId, ShownKeyOf(r).DataSource, ShownKeyOf(r).SyncIdentifier))),
                legacyId, uploadedSource, edit);

        private (string? DataSource, string? SyncIdentifier)? SyncKeyOfAddedPartAmong(
            IEnumerable<(Type Model, string? LegacyId, string? DataSource, string? SyncIdentifier)> rows,
            string? legacyId, string? uploadedSource, bool edit)
        {
            if (legacyId is null)
                return null;

            var tables = rows
                .Where(r => r.LegacyId == legacyId && !OfAnother.Contains((r.Model, legacyId)))
                .OrderBy(r => LegacyTreatmentTables.CorrelationRank(r.Model))
                .Select(r => (r.DataSource, r.SyncIdentifier));
            // A span may hold the uploader's own source cut, and the added part keeps the whole of it.
            var spans = SpanRows.GetValueOrDefault(legacyId, [])
                .Select(r => (r.Source == StateSpan.StoredSource(uploadedSource) ? uploadedSource : r.Source, (string?)null));
            return StoredDataSourceExtensions.SyncKeyOfAddedPart([.. tables, .. spans], uploadedSource, edit);
        }

        /// <summary>
        /// The sync key of the live <typeparamref name="TRecord"/> stored under <paramref name="legacyId"/>, or
        /// <see langword="null"/> when none is. One the caller's history clamp hides counts only for a part whose
        /// <paramref name="recency"/> is before the window.
        /// </summary>
        public (string? DataSource, string? SyncIdentifier)? KeyOf<TRecord>(string? legacyId, DateTime? recency)
            where TRecord : V4Models.IV4Record =>
            ClampShows(recency)
                ? StoredUnder(Of<TRecord>(), legacyId) is { } shown ? KeyHeldBy(shown) : null
                : Group.FirstOrDefault(r => r.Model == typeof(TRecord) && r.LegacyId == legacyId) is { } row
                ? (row.DataSource, row.SyncIdentifier)
                : null;

        /// <summary>
        /// Whether the caller's history clamp limits it and no live row it shows under <paramref name="legacyId"/>
        /// holds <paramref name="key"/>, so the key is read from a row it hides.
        /// </summary>
        public bool HidesKey(string legacyId, (string? DataSource, string? SyncIdentifier) key) =>
            Clamped && !Records.Values.SelectMany(rows => rows).Any(r => r.LegacyId == legacyId && ShownKeyOf(r) == key);

        /// <summary>
        /// As <see cref="HidesKey"/>, for the source alone, as a span stores it, whether a row or a span holds it.
        /// </summary>
        public bool HidesSource(string legacyId, string? source) =>
            Clamped
            && !Records.Values.SelectMany(rows => rows).Any(r => r.LegacyId == legacyId && ShownKeyOf(r).DataSource == source)
            && !SpanRows.GetValueOrDefault(legacyId, []).Any(r => r.Source == StateSpan.StoredSource(source));

        /// <summary>
        /// The source of the live span stored under <paramref name="legacyId"/>, whatever its category: an edit may
        /// change it.
        /// </summary>
        public string? SourceOfSpan(string legacyId) => SpanRows[legacyId][0].Source;

        /// <summary>Whether a live treatment span is stored under <paramref name="legacyId"/>, of any category.</summary>
        public bool HoldsSpan(string legacyId) => SpanRows.ContainsKey(legacyId);

        /// <summary>The live rows read from the table of <typeparamref name="TRecord"/>.</summary>
        public IEnumerable<TRecord> Of<TRecord>() where TRecord : V4Models.IV4Record =>
            Records.TryGetValue(typeof(TRecord), out var rows) ? rows.Cast<TRecord>() : [];

        /// <summary>
        /// The correlation id each legacy id's group carries, from the first table holding a non-empty one,
        /// in <see cref="LegacyTreatmentTables.ByCorrelationPrecedence"/>, less <see cref="OfAnother"/>.
        /// </summary>
        public Dictionary<string, Guid> CorrelationIds()
        {
            var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var row in Group.OrderBy(r => LegacyTreatmentTables.CorrelationRank(r.Model)))
            {
                if (row.CorrelationId is { } correlationId && correlationId != Guid.Empty
                    && !OfAnother.Contains((row.Model, row.LegacyId)))
                    ids.TryAdd(row.LegacyId, correlationId);
            }

            return ids;
        }

        /// <summary>The models of <see cref="DecomposedTreatmentTables"/> a live row of each legacy id's group is stored as.</summary>
        public Dictionary<string, HashSet<Type>> Kinds() =>
            Group.GroupBy(r => r.LegacyId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(r => r.Model).ToHashSet(), StringComparer.Ordinal);

        /// <summary>The legacy ids a live row, or a span the caller's history clamp shows, is stored under.</summary>
        public IEnumerable<string> LegacyIds() => Group.Select(r => r.LegacyId).Concat(SpanRows.Keys);

        /// <summary>The legacy ids a live row the caller's history clamp shows is stored under.</summary>
        public HashSet<string> Shown() =>
            [.. Records.Values.SelectMany(rows => rows).Select(r => r.LegacyId).OfType<string>()];
    }

    private static T? StoredUnder<T>(IEnumerable<T> rows, string? legacyId) where T : V4Models.IV4Record =>
        legacyId is null ? default : rows.FirstOrDefault(r => r.LegacyId == legacyId);

    private async Task<StoredRows> LoadStoredAsync(IEnumerable<string?> legacyIds, CancellationToken ct)
    {
        var ids = legacyIds.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return new StoredRows(
                new Dictionary<Type, IReadOnlyList<V4Models.IV4Record>>(), [],
                ClampedAt: null, new Dictionary<string, List<(string Category, string? Source)>>());

        Dictionary<string, List<(string Category, string? Source)>> spanRows;
        await using (var db = await _contexts.CreateAsync(ct))
        {
            // Live rows only: SyncKeyOfAddedPart reads one span per legacy id, which the live-row partial unique
            // index on legacy id guarantees. Reading deleted spans too would break that.
            spanRows = (await StoredTreatmentSpans(db, ids).AsNoTracking().WithSourcesShownTo(db)
                    .Select(s => new { s.LegacyId, s.Category, s.Source })
                    .ToListAsync(ct))
                .GroupBy(s => s.LegacyId!)
                .ToDictionary(g => g.Key, g => g.Select(s => (s.Category, s.Source)).ToList(), StringComparer.Ordinal);
        }

        var records = new Dictionary<Type, IReadOnlyList<V4Models.IV4Record>>();
        foreach (var table in LegacyTreatmentTables.ByCorrelationPrecedence)
            records[table.Model] = await table.Records.GetByLegacyIdsAsync(_repositories, ids, ct);

        var lifted = await _keys.GetStoredGroupRowsAsync(ids, ct);
        IReadOnlyList<StoredGroupRow> group = lifted
            ?? [.. records.SelectMany(table => table.Value
                .Where(r => r.LegacyId is not null)
                .Select(r => new StoredGroupRow(
                    table.Key, r.LegacyId!, r.CorrelationId, r.DataSource, (r as V4Models.ISyncIdentified)?.SyncIdentifier,
                    r is V4Models.TempBasal { ExtendedBolusRate: not null },
                    r is V4Models.BolusCalculation calculation && TreatmentUploadedEventType.For(
                        calculation, records[typeof(V4Models.Bolus)].OfType<V4Models.Bolus>()
                            .FirstOrDefault(b => b.LegacyId == calculation.LegacyId)) is not null)))];

        DateTime? clampedAt = lifted is null ? null : _time.GetUtcNow().UtcDateTime;
        return new StoredRows(records, group, clampedAt, spanRows);
    }

    /// <summary>
    /// The pump each writing treatment that attributes a record to one names, created in the device
    /// registry if new, in one call.
    /// </summary>
    private async Task<Dictionary<int, Guid?>> ResolvePumpsAsync(IReadOnlyList<BatchTreatment> writing, CancellationToken ct)
    {
        var attributed = writing
            .Where(w => w.Classification.Writes<V4Models.Bolus>() || w.Classification.Writes<V4Models.DeviceEvent>()
                || w.Classification.Writes<V4Models.ProfileActivation>() || w.Classification.Writes<V4Models.TempBasal>())
            .ToList();
        if (attributed.Count == 0)
            return [];

        var ids = await _deviceService.ResolveManyAsync(
            [.. attributed.Select(w => new DeviceSighting(
                V4Models.DeviceCategory.InsulinPump, w.Treatment.PumpType, w.Treatment.PumpSerial, w.Treatment.Mills))],
            ct);
        return attributed.Zip(ids).ToDictionary(p => p.First.Index, p => p.Second);
    }

    /// <summary>
    /// Per stored legacy id whose bolus is stored under it in its group, the carb intake served with that
    /// bolus as a Meal Bolus, in one query, and whether the caller's history clamp hides it. The treatment's
    /// carbs update that carb intake, which keeps the legacy and sync ids its source re-syncs it by, since a
    /// connector keys a meal's halves apart. The bolus and its carbs are paired whether or not the clamp shows
    /// them (<see cref="ICarbIntakeRepository.GetGroupCarbsAsync"/>), so a clamped writer re-sending a meal
    /// updates the carbs it would update unclamped rather than adding a second. A meal of
    /// <paramref name="sentWithoutCarbs"/> has those a client is served, when there are any: a larger held food log
    /// beside them is not what it was sent without. With <paramref name="among"/>, given whether the writer of the bolus
    /// wrote the carbs too, only the carbs it admits are looked at, and those under the bolus's own legacy id. It is not
    /// asked about carbs under the legacy id of another bolus of the group, which are that bolus's.
    /// </summary>
    private async Task<Dictionary<string, MealCarbs>> LoadMealCarbsAsync(
        IEnumerable<string?> legacyIds, IReadOnlySet<string> sentWithoutCarbs, StoredRows stored, IReadOnlyDictionary<string, Guid> storedCorrelations,
        CancellationToken ct, Func<StoredCarbIntake, bool, bool>? among = null)
    {
        // The first bolus row under each legacy id, as StoredUnder picks it from the shown rows.
        var bolusGroups = stored.Group
            .Where(r => r.Model == typeof(V4Models.Bolus))
            .GroupBy(r => r.LegacyId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().CorrelationId, StringComparer.Ordinal);
        var paired = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var legacyId in legacyIds)
        {
            if (legacyId is { } id
                && storedCorrelations.TryGetValue(id, out var correlationId)
                && bolusGroups.GetValueOrDefault(id) == correlationId)
                paired[id] = correlationId;
        }

        if (paired.Count == 0)
            return [];

        var carbs = (await _repositories.CarbIntakes.GetGroupCarbsAsync(paired.Values.Distinct(), ct)).ToList();
        Guid[] keyedApart =
        [
            .. paired.Where(p => carbs.Any(c => c.Record.CorrelationId == p.Value && c.Record.LegacyId != p.Key))
                .Select(p => p.Value).Distinct(),
        ];
        var boluses = keyedApart.Length == 0
            ? []
            : (await _repositories.Boluses.GetGroupBolusesAsync(keyedApart, ct)).ToList();
        var meals = new Dictionary<string, MealCarbs>(StringComparer.Ordinal);
        foreach (var (id, correlationId) in paired)
        {
            var bolus = boluses.Where(b => b.CorrelationId == correlationId && b.LegacyId == id).ToList();
            var otherBoluses = boluses.Where(b => b.CorrelationId == correlationId && b.LegacyId != id).Select(b => b.LegacyId).ToHashSet();
            var hidden = HiddenMealCarbsScope.Of(id).Select(c => c.Id).ToHashSet();
            // Carbs sent with a bolus that is served none are its hidden ones: stored beside those, they would count twice.
            var ofGroup = carbs.Where(c => c.Record.CorrelationId == correlationId)
                .Where(c => hidden.Count == 0 || FoodLogCarbs.ServedToLoops(c.Record.SyncIdentifier))
                .ToLookup(c => hidden.Contains(c.Record.Id));
            var group = (ofGroup[false].Any() || sentWithoutCarbs.Contains(id) ? ofGroup[false] : ofGroup[true])
                .Where(c => among is null || c.Record.LegacyId == id
                    || (!(c.Record.LegacyId is { Length: > 0 } other && otherBoluses.Contains(other)) && among(c, c.AreOfTheWriterOf(bolus))))
                .ToList();
            var served = sentWithoutCarbs.Contains(id)
                ? LegacyTreatmentTables.MealHalf(group.Select(c => c.Record).Where(c => FoodLogCarbs.ServedToLoops(c.SyncIdentifier)))
                : null;
            if ((served ?? LegacyTreatmentTables.MealHalf(group.Select(c => c.Record))) is { } meal)
            {
                var half = group.First(c => ReferenceEquals(c.Record, meal));
                meals[id] = new MealCarbs(half, half.AreOfTheWriterOf(bolus));
            }
        }

        return meals;
    }

    /// <summary>
    /// Takes out of <paramref name="mealCarbs"/> those of an uploaded meal whose own carbs a person deleted. The ones
    /// left in its group are others, so the meal's stay deleted, rather than written onto them.
    /// </summary>
    private async Task LeaveCarbsOfDeletedOnesAsync(
        IEnumerable<BatchTreatment> writing, Dictionary<string, MealCarbs> mealCarbs, CancellationToken ct)
    {
        if (!Uploaded)
            return;

        string[] others =
        [
            .. writing.Where(w => !w.Edits && w.Classification.Writes<V4Models.CarbIntake>()).Select(w => w.Treatment.Id).OfType<string>()
                .Where(id => mealCarbs.TryGetValue(id, out var carbs) && carbs.Record.LegacyId != id),
        ];
        if (others.Length == 0 || await _repositories.CarbIntakes.GetHeldLegacyIdsAsync(others, ct) is not { } held)
            return;

        foreach (var id in held.DeletedByUser)
            mealCarbs.Remove(id);
    }

    /// <summary>
    /// The carb intake served with a bolus (<see cref="LoadMealCarbsAsync"/>). <paramref name="OfBolusWriter"/> is read only
    /// for carbs that are not under the bolus's legacy id.
    /// </summary>
    private sealed record MealCarbs(StoredCarbIntake Stored, bool OfBolusWriter)
    {
        public V4Models.CarbIntake Record => Stored.Record;

        public bool Hidden => Stored.Hidden;
    }

    /// <summary>
    /// Whether the batch is an upload: neither read from Nightscout nor published by a connector, whose source says
    /// itself which carbs its document holds.
    /// </summary>
    private static bool Uploaded => !(ReadFromNightscout || UpstreamFingerprintScope.IsConnectorPublish);

    /// <summary>
    /// Puts each uploaded bolus that was taken back, and whose carbs of another writer stayed, back in its group in
    /// <paramref name="correlationIds"/>, so it is served with them again. One that comes back at another time is not:
    /// reads serve a meal at the time of its bolus, which would move the carbs. Returns the carbs of each, by its legacy id.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, LeftCarbs>> LoadLeftCarbsAsync(
        IReadOnlyList<Treatment> treatments, StoredRows stored, Dictionary<string, Guid> correlationIds, CancellationToken ct)
    {
        if (!Uploaded)
            return NoLeftCarbs;

        var returning = new Dictionary<string, (int Index, DateTime At)>(StringComparer.Ordinal);
        foreach (var (index, treatment) in treatments.Index().Where(t => t.Item.IsValid != false && t.Item.Insulin > 0))
        {
            if (treatment.Id is { } sent && !correlationIds.ContainsKey(sent) && !stored.HoldsSpan(sent)
                && !TreatmentClientId.IsSynthetic(sent))
                returning[sent] = (index, treatment.Mills.ToUtcDateTime());
        }

        var groups = returning.Count == 0
            ? []
            : (await _repositories.Boluses.GetDeletedGroupsWithCarbsAsync(returning.Keys, ct) ?? NoDeletedGroups)
                .Where(g => (g.Value.Timestamp - returning[g.Key].At).Duration() <= DuplicateMatchingWindow.Width)
                .ToDictionary(StringComparer.Ordinal);
        if (groups.Count == 0)
            return NoLeftCarbs;

        foreach (var (id, group) in groups)
            correlationIds[id] = group.CorrelationId;
        Guid[] left = [.. groups.Values.Select(g => g.CorrelationId).Distinct()];
        var ofBoluses = (await _repositories.Boluses.GetGroupBolusesAsync(left, ct)).Select(b => b.LegacyId).OfType<string>().ToHashSet();
        var carbs = (await _repositories.CarbIntakes.GetGroupCarbsAsync(left, ct)).ToLookup(c => c.Record.CorrelationId!.Value);
        var named = treatments.Index().Where(t => t.Item.Id is not null).ToLookup(t => t.Item.Id!, StringComparer.Ordinal);

        LeftCarbs LeftFor(string bolus, DeletedBolusGroup group)
        {
            var served = carbs[group.CorrelationId].Where(c => FoodLogCarbs.ServedToLoops(c.Record.SyncIdentifier)).ToList();
            // Carbs the batch names itself are as it leaves them. Those it takes back after the bolus are there when the bolus
            // comes back, so the bolus's are still those.
            bool There(V4Models.CarbIntake c) =>
                c.LegacyId is not { Length: > 0 } id || named[id].All(t => t.Item.IsValid == false && t.Index > returning[bolus].Index);
            return new LeftCarbs(
                [.. served.Where(c => !c.Hidden && !(c.Record.LegacyId is { } id && named.Contains(id))).Select(c => c.Record)],
                group.CarbsDeleted
                    ? []
                    : [.. served.Select(c => c.Record).Where(c => There(c) && !(c.LegacyId is { } id && ofBoluses.Contains(id)))]);
        }

        return groups.ToDictionary(g => g.Key, g => LeftFor(g.Key, g.Value), StringComparer.Ordinal);
    }

    /// <summary>
    /// The carbs left in the group of a bolus that was taken back (<see cref="LoadLeftCarbsAsync"/>).
    /// </summary>
    /// <param name="Shown">
    /// Those served that the caller's history clamp shows and the batch does not name, reported with the bolus: they were
    /// served apart from it until now.
    /// </param>
    /// <param name="MayBeSent">
    /// Those that may be the ones the bolus is now sent with: the served ones, but those under another bolus's id. None when
    /// carbs went with the bolus, since those that stayed were then beside the bolus's own.
    /// </param>
    private sealed record LeftCarbs(IReadOnlyList<V4Models.CarbIntake> Shown, IReadOnlyList<V4Models.CarbIntake> MayBeSent);

    /// <summary>
    /// Whether <paramref name="sent"/> is one of <paramref name="left"/> sent again, by the time and amount within which
    /// the linker takes the records of two sources for one. It takes no two of one source, so it would count these twice.
    /// </summary>
    private static bool IsOneOf(IReadOnlyList<V4Models.CarbIntake> left, V4Models.CarbIntake sent) =>
        sent.Carbs > 0 && left.Any(c => (c.Timestamp - sent.Timestamp).Duration() <= DuplicateMatchingWindow.Width
            && PumpStep.Within(c.Carbs, sent.Carbs, DuplicateMatchingWindow.CarbsTolerance));

    /// <summary>
    /// Takes out of the carbs an upload's meals were sent without those that are not the uploader's to remove
    /// (<see cref="MealCarbsOwnership"/>). Carbs with no legacy id and no writer may be a person's beside a connector's
    /// bolus, so they stay whatever their source. An edit names the meal as it is served, so it removes the carbs it
    /// leaves out, whoever wrote them. What a source took out is decided by what it was sent
    /// (<see cref="KeepUnkeyedMealCarbsUnknownToSourceAsync"/>).
    /// </summary>
    private void KeepMealCarbsOfOtherWriters(BatchModels models, IReadOnlyDictionary<string, MealCarbs> mealCarbs)
    {
        if (!Uploaded)
            return;

        var sender = _auditContext.WriterGrantId;
        var edited = models.Classified.Where(t => t.Edits).Select(t => t.Treatment.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var meal in models.AbsentMealCarbs.Keys.Except(edited).ToList())
        {
            if (!mealCarbs[meal].Stored.GoWithTheirBolus(sender, mealCarbs[meal].OfBolusWriter))
                models.AbsentMealCarbs.Remove(meal);
        }

        foreach (var meal in models.AbsentUnkeyedMealCarbs.Keys.Except(edited).ToList())
        {
            if (!mealCarbs[meal].Stored.WasWrittenBy(sender))
                models.AbsentUnkeyedMealCarbs.Remove(meal);
        }
    }

    /// <summary>
    /// The records the treatments left out of the batch (<see cref="LeftOutTreatments"/>) name, by model
    /// (<see cref="StateSpan"/> for a treatment span) and legacy id. An echo and an unchanged one name whatever is
    /// stored under their id, and any other only what it would be stored as, so one the source re-typed keeps nothing
    /// it no longer describes. An invalid one is a delete, and names nothing.
    /// </summary>
    private LeftOutRecords ReadLeftOut()
    {
        var whole = LeftOutTreatments.Echoes.Select(e => LegacyIdCase.Stored(e.Id)).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var meals = whole.ToHashSet(StringComparer.Ordinal);
        whole.UnionWith(LeftOutTreatments.Unchanged.Where(t => t.IsValid != false)
            .Select(t => LegacyIdCase.Stored(t.Id)).OfType<string>());
        var unwritten = new Dictionary<Type, HashSet<string>>();
        var withCarbs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var treatment in LeftOutTreatments.Unchanged.Concat(LeftOutTreatments.Unwritten))
        {
            if (treatment.IsValid == false || LegacyIdCase.Stored(treatment.Id) is not { Length: > 0 } id)
                continue;

            var c = ClassifyTreatment(treatment);
            HashSet<Type> models = [.. c.Tables, .. c.Keeps];
            if (models.Contains(typeof(V4Models.Bolus)) && models.Contains(typeof(V4Models.CarbIntake)))
                meals.Add(id);
            if (models.Contains(typeof(V4Models.CarbIntake))
                && (treatment.Carbs is > 0 || treatment.UnreadDoses.HasFlag(UnreadDoses.Carbs)))
                withCarbs.Add(id);
            if (c.WritesSpan)
                models.Add(typeof(StateSpan));
            foreach (var model in models)
            {
                if (!unwritten.TryGetValue(model, out var ids))
                    unwritten[model] = ids = new HashSet<string>(StringComparer.Ordinal);
                ids.Add(id);
            }
        }

        return new LeftOutRecords(whole, unwritten, withCarbs, meals);
    }

    /// <summary>What <see cref="ReadLeftOut"/> found the treatments left out of the batch to name.</summary>
    /// <param name="Whole">The legacy ids whose records stand whole.</param>
    /// <param name="ByModel">The legacy ids the others name, by the model of the record.</param>
    /// <param name="WithCarbs">The legacy ids of those that hold carbs, and not only 0 g, fat or protein.</param>
    /// <param name="Meals">The legacy ids whose bolus keeps the carbs of its group: an echo, or both insulin and carbs.</param>
    private sealed record LeftOutRecords(
        IReadOnlySet<string> Whole, IReadOnlyDictionary<Type, HashSet<string>> ByModel, IReadOnlySet<string> WithCarbs,
        IReadOnlySet<string> Meals)
    {
        /// <summary>Whether the source still serves the carbs stored under <paramref name="legacyId"/>.</summary>
        public bool ServesCarbs(string legacyId) => Whole.Contains(legacyId) || WithCarbs.Contains(legacyId);

        public string[] IdsOf(Type model) => [.. Whole.Union(ByModel.GetValueOrDefault(model) ?? [])];
    }

    /// <summary>
    /// The live rows of the treatments left out of the batch, in each table <paramref name="planned"/> deletes from.
    /// With the carbs go those in the group of a served meal, whatever id they hold: an echoed bolus says nothing
    /// changed about its meal, and any other names its carbs itself. An echo in the batch
    /// (<paramref name="echoed"/>) has its own rows in <see cref="StoredRows.Records"/>.
    /// </summary>
    private async Task<IReadOnlyDictionary<Type, IReadOnlyList<V4Models.IV4Record>>> LoadServedAsync(
        Drop planned, IReadOnlySet<string?> echoed, LeftOutRecords leftOut, StoredRows stored, CancellationToken ct)
    {
        var served = new Dictionary<Type, IReadOnlyList<V4Models.IV4Record>>();
        foreach (var table in LegacyTreatmentTables.ByCorrelationPrecedence)
        {
            var read = planned.Tables.ContainsKey(table.Model)
                || (planned.TakesCarbs && (table.Model == typeof(V4Models.CarbIntake) || table.Model == typeof(V4Models.Bolus)));
            if (read && leftOut.IdsOf(table.Model) is { Length: > 0 } ids)
                served[table.Model] = await table.Records.GetByLegacyIdsAsync(_repositories, ids, ct);
        }

        if (!planned.TakesCarbs)
            return served;

        var boluses = (served.GetValueOrDefault(typeof(V4Models.Bolus)) ?? [])
            .Where(b => LegacyIdCase.Stored(b.LegacyId) is { } id && leftOut.Meals.Contains(id))
            .Concat(stored.Of<V4Models.Bolus>().Where(b => echoed.Contains(LegacyIdCase.Stored(b.LegacyId))));
        var groups = boluses.Select(b => b.CorrelationId).OfType<Guid>().Where(id => id != Guid.Empty).Distinct().ToList();
        if (groups.Count > 0)
            served[typeof(V4Models.CarbIntake)] =
            [
                .. served.GetValueOrDefault(typeof(V4Models.CarbIntake)) ?? [],
                .. (await _repositories.CarbIntakes.GetGroupCarbsAsync(groups, ct)).Select(c => c.Record),
            ];
        return served;
    }

    /// <summary>
    /// The copies <paramref name="planned"/> takes with the rows of re-typed treatments that the pull's source still
    /// holds as records of their type (<see cref="ServedRecords"/>). Another call of the pull may have read them, or
    /// may yet, and no call knows what the others read. A kept copy spares its whole group, so the rest of the group is
    /// not asked for. An upstream edit takes no copies, and outside a pull there is no source to ask.
    /// </summary>
    /// <param name="planned">What the batch drops.</param>
    /// <param name="invalidated">The legacy ids whose rows the batch deletes as invalid, which spare no copy.</param>
    /// <param name="stored">The rows stored before the batch.</param>
    /// <param name="treatmentOf">The treatment of the batch with a legacy id.</param>
    /// <param name="ct">Cancels the questions.</param>
    /// <exception cref="RecordUnansweredException">The source did not answer.</exception>
    private async Task<IReadOnlyDictionary<Type, List<Guid>>> AskForCopiesAsync(
        Drop planned, IReadOnlySet<string> invalidated, StoredRows stored, Func<string, Treatment> treatmentOf, CancellationToken ct)
    {
        var served = new Dictionary<Type, List<Guid>>();
        if (!ServedRecords.CanAsk)
            return served;

        bool TakesCopies(string id) => DuplicatesOf(planned.CauseOf(id)) == DuplicateDelete.EveryCopy;
        await using var db = await _contexts.CreateAsync(ct);
        foreach (var table in DecomposedTreatmentTables.All)
        {
            var isCarbs = table.Model == typeof(V4Models.CarbIntake);
            var meals = isCarbs ? planned.MealCarbs.Where(m => TakesCopies(m.Key)).ToList() : [];
            var unkeyed = isCarbs ? planned.UnkeyedMealCarbs.Where(m => TakesCopies(m.Key)).ToList() : [];
            string[] retyped = [.. (planned.Tables.GetValueOrDefault(table.Model) ?? []).Where(TakesCopies)];
            string[] legacyIds = [.. retyped, .. meals.Select(m => m.Value.LegacyId!)];
            Guid[] rowIds = [.. unkeyed.Select(m => m.Value.Id)];
            if (legacyIds.Length == 0 && rowIds.Length == 0)
                continue;

            var kept = KeptRows(
                table.Model, planned.Deleting(table.Model).Union(invalidated).ToHashSet(), planned.UnkeyedMealCarbs.Keys, stored,
                new TreatmentDecomposition());
            var read = treatmentOf(retyped.Concat(meals.Select(m => m.Key)).Concat(unkeyed.Select(m => m.Key)).First());
            await AskAsync(table.Model, await table.CopiesTakenWithAsync(db, legacyIds, rowIds, kept, ct), read);
        }

        string[] spans = [.. planned.Spans.Where(TakesCopies)];
        if (spans.Length > 0)
        {
            var kept = await SpanRowIdsAsync(
                db, [.. KeptSpans(planned, stored, new TreatmentDecomposition()).Except(invalidated)], ct);
            await AskAsync(
                typeof(StateSpan),
                await DecomposedTreatmentTables.SpanCopiesTakenWithAsync(db, StoredTreatmentSpans(db, spans), kept, ct),
                treatmentOf(spans[0]));
        }

        return served;

        async Task AskAsync(Type model, IReadOnlyList<LinkedCopy> copies, Treatment read)
        {
            var meals = model == typeof(V4Models.CarbIntake) ? await MealIdsOfAsync(db, [.. copies.Select(c => c.Id)], ct) : null;
            foreach (var group in copies.Where(c => LegacyIdCase.Stored(c.LegacyId) is not { } id || !invalidated.Contains(id))
                .GroupBy(c => c.Group))
            {
                foreach (var copy in group)
                {
                    var question = new StoredCopy(
                        copy.LegacyId is { Length: > 0 } id ? id : copy.Id.ToString(), copy.Id, copy.At,
                        document => StoresAs(document, model), read)
                    {
                        OtherIds = [.. meals?[copy.Id] ?? []],
                    };
                    if (!await ServedRecords.StillServedAsync(question, ct))
                        continue;

                    if (!served.TryGetValue(model, out var rows))
                        served[model] = rows = [];
                    rows.Add(copy.Id);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The ids write-back can have sent each of <paramref name="carbs"/> under with a bolus of its group, by row id: it
    /// sends a meal as one document under the bolus's legacy id, or its carbs apart
    /// (<see cref="PreBolusSplit.WriteBackCarbsId"/>).
    /// </summary>
    private static async Task<ILookup<Guid, string>> MealIdsOfAsync(NocturneDbContext db, Guid[] carbs, CancellationToken ct)
    {
        var meals = carbs.Length == 0
            ? []
            : await db.CarbIntakes.AsNoTracking().Where(c => carbs.Contains(c.Id) && c.CorrelationId != null && c.CorrelationId != Guid.Empty)
                .Join(
                    db.Boluses.AsNoTracking().Where(b => b.LegacyId != null),
                    c => c.CorrelationId, b => b.CorrelationId, (c, b) => new { c.Id, Meal = b.LegacyId! })
                .ToListAsync(ct);
        return meals.SelectMany(m => new[] { m.Meal, PreBolusSplit.WriteBackCarbsId(m.Meal) }.Select(id => (m.Id, Key: id)))
            .ToLookup(m => m.Id, m => m.Key);
    }

    /// <summary>Whether <paramref name="treatment"/> is stored as, or keeps, a row of <paramref name="model"/>.</summary>
    private bool StoresAs(Treatment treatment, Type model)
    {
        var c = ClassifyTreatment(treatment);
        return c.Tables.Contains(model) || c.Keeps.Contains(model) || (model == typeof(StateSpan) && c.WritesSpan);
    }

    private static async Task<Guid[]> SpanRowIdsAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct) =>
        legacyIds.Length == 0 ? [] : await StoredTreatmentSpans(db, legacyIds).Select(s => s.Id).ToArrayAsync(ct);

    /// <summary>
    /// Takes out of <see cref="BatchModels.AbsentUnkeyedMealCarbs"/>, in a connector's publish or an import, the carbs
    /// the source never held. Carbs with no legacy id were entered in Nocturne, so a source that serves their bolus
    /// without carbs took them out only when write-back had sent it those carbs and the document is an upstream edit.
    /// </summary>
    private async Task KeepUnkeyedMealCarbsUnknownToSourceAsync(BatchModels models, CancellationToken ct)
    {
        if (models.AbsentUnkeyedMealCarbs.Count == 0
            || !(ReadFromNightscout || UpstreamFingerprintScope.IsConnectorPublish))
            return;

        var edited = models.Classified.Where(t => UpstreamEditOf(t.Treatment) is not null)
            .Select(t => t.Treatment.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        Guid[] candidates = [.. models.AbsentUnkeyedMealCarbs.Where(m => edited.Contains(m.Key)).Select(m => m.Value.Id)];
        var sent = candidates.Length == 0 ? new HashSet<Guid>() : await _keys.GetSentRowsAsync(candidates, ct);
        foreach (var (meal, carbs) in models.AbsentUnkeyedMealCarbs.ToList())
        {
            if (!sent.Contains(carbs.Id))
                models.AbsentUnkeyedMealCarbs.Remove(meal);
        }
    }

    /// <summary>
    /// Writes the meal carbs the batch updates by row id: keys those stored with no legacy id, which the carbs
    /// upsert then matches, and writes those of <see cref="BatchModels.MealCarbsByRow"/>, adding them to
    /// <paramref name="result"/> as written. A row the store refuses rejects its treatment, as
    /// <see cref="UpsertTableAsync{TRecord}"/> does a record.
    /// </summary>
    private async Task UpdateMealCarbsAsync(
        BatchModels models, TreatmentDecomposition result, Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin,
        CancellationToken ct)
    {
        foreach (var meal in models.UnkeyedMealCarbs)
            await StoreRefusal.WriteEachRefusedAloneAsync<V4Models.CarbIntake>(
                [meal], _ => _repositories.CarbIntakes.UpdateAsync(meal.Id, meal, origin, ct), Reject);

        List<(Guid Id, V4Models.CarbIntake Sent)> byRow = [];
        foreach (var (stored, sent) in models.MealCarbsByRow)
        {
            if (stored.Hidden || !await HoldEditedFoodLogAsync(stored.Record, sent, result, treatmentOf, origin, ct))
                byRow.Add((stored.Record.Id, sent));
        }

        if (byRow.Count == 0)
            return;

        await StoreRefusal.WriteEachRefusedAloneAsync<(Guid Id, V4Models.CarbIntake Sent)>(
            byRow,
            async halves =>
            {
                var written = await _repositories.CarbIntakes.UpdateMealHalvesAsync(halves, origin, ct);
                result.UpdatedRecords.AddRange(written.Updated);
                result.UnchangedRecords.AddRange(written.Unchanged);
            },
            (half, refusal) => Reject(half.Sent, refusal));

        void Reject(V4Models.CarbIntake meal, Exception refusal)
        {
            if (treatmentOf(meal) is { } index)
                result.Reject(index, refusal);
        }
    }

    /// <summary>
    /// The pump-mode spans the suspension fold reads, in one query when the batch carries a pump suspend
    /// or resume: every open one, those overlapping the batch's window, and the first after it. The window
    /// covers each event's <see cref="PumpModeSpanClock.Transition.ReadAt"/>, so the spans are read once the
    /// device events are stored and their arrivals known. The fold reads spans and events past the caller's history
    /// clamp, as <see cref="PumpSuspensionFold.ReadSpansAsync"/> does.
    /// </summary>
    /// <param name="transitions">The transitions of the batch's suspends and resumes.</param>
    /// <param name="ct">Cancels the read.</param>
    private async Task<SpanState> PreloadSpansAsync(IEnumerable<PumpModeSpanClock.Transition> transitions, CancellationToken ct)
    {
        var at = transitions.SelectMany(t => t.ReadAt).ToList();
        return new SpanState(at.Count == 0
            ? []
            : await _stateSpanService.GetStateSpansAroundPastClampAsync(
                StateSpanCategory.PumpMode, at.Min(), at.Max(), [null], PumpModeSpanClock.FollowingRead, ct));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default) =>
        _repositories.DeviceEvents.GetKeyedArrivalsAsync(from, storedAfter, V4Models.PumpSuspensionEvents.Types, count, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Each stored event is projected back to the treatment it was decomposed from, under the legacy id
    /// its span is keyed to, and arrives when its device event was stored.
    /// </remarks>
    public async Task ReplayPumpSuspensionsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin,
        CancellationToken ct = default)
    {
        var stored = (await _repositories.DeviceEvents.GetByIdsAsync(deviceEventIds, ct)).Where(V4Models.PumpSuspensionEvents.Reads).ToList();
        if (stored.Count == 0)
            return;

        var (spans, _, freed) = await FoldStoredAsync(stored, stored.Max(e => e.CreatedAt), rewriteSpans: true, ct);
        await _stateSpanService.WriteRefoldedPumpModeSpansAsync(spans.Changed, spans.Opened, origin, cancellationToken: ct);
        await FoldUncoveredAsync(freed, origin);
    }

    /// <inheritdoc />
    public async Task FoldPumpSuspensionsAsync(
        IReadOnlyList<V4Models.DeviceEvent> stored, WriteOrigin origin, CancellationToken ct = default)
    {
        var folded = stored.Where(V4Models.PumpSuspensionEvents.Reads).ToList();
        if (folded.Count == 0)
            return;

        var (spans, sources, freed) = await FoldStoredAsync(folded, storedBy: null, rewriteSpans: false, ct);
        var result = new TreatmentDecomposition();
        foreach (var (span, source) in sources)
            result.SpanOwners[span] = source.CorrelationId;
        await spans.WriteAsync(_stateSpanService, result, result.SpanOwners, origin, ct);
        await FoldUncoveredAsync(freed, origin);
    }

    /// <inheritdoc />
    public async Task FoldRestoredPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds)
    {
        try
        {
            var ids = await _repositories.DeviceEvents.WithCopiesAsync(deviceEventIds, CancellationToken.None);
            await RestoreEditedSuspensionsAsync(ids);
            var restored = await _repositories.DeviceEvents.GetByIdsAsync(ids, CancellationToken.None);
            await FoldPumpSuspensionsAsync([.. restored, .. await ResumesOfOneInstantAsync(restored)], WriteOrigin.Live, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not folded again after a restore of device events");
        }
    }

    /// <summary>
    /// Brings back the suspensions that the restored suspends among <paramref name="deviceEventIds"/> had opened and a person
    /// edited, with what the person set. One whose end the person did not set ends at the next stored record that ends it.
    /// </summary>
    private async Task RestoreEditedSuspensionsAsync(IReadOnlyCollection<Guid> deviceEventIds)
    {
        List<string> keys =
        [
            .. (await _repositories.DeviceEvents.GetByIdsAsync(deviceEventIds, CancellationToken.None))
                .Where(e => V4Models.PumpSuspensionEvents.Reads(e) && e.EventType == DeviceEventType.PumpSuspend)
                .Select(e => PumpSuspensionSpanKeys.OfDeviceEvent(e.LegacyId!)),
        ];
        if (keys.Count == 0)
            return;

        var restored = await _stateSpanService.RestoreEditedPumpSuspensionsAsync(keys, WriteOrigin.Live, CancellationToken.None);
        List<StateSpan> toEnd = [.. restored.Where(r => !r.EndEdited).Select(r => r.Span)];
        if (toEnd.Count > 0)
            await SettleAsNoOneAsync(settling => settling._removedPumpEvents.EndAgainAsync(toEnd, WriteOrigin.Live, CancellationToken.None));
    }

    /// <summary>
    /// The stored resumes of the instant of each suspend of <paramref name="stored"/> whose suspension, deleted with it, had
    /// ended at its own start. The two were uploaded together, the suspend first, and only their order says that the pump
    /// was not suspended after it. No row keeps that order, but the deleted suspension shows it.
    /// </summary>
    /// <remarks>A resume restored at the time of a suspend leaves no such trace, so that suspension stays as it is.</remarks>
    private async Task<IReadOnlyList<V4Models.DeviceEvent>> ResumesOfOneInstantAsync(IReadOnlyList<V4Models.DeviceEvent> stored)
    {
        var resumes = new List<V4Models.DeviceEvent>();
        foreach (var suspend in stored.Where(e => V4Models.PumpSuspensionEvents.Reads(e) && e.EventType == DeviceEventType.PumpSuspend))
        {
            var was = await _stateSpanService.GetResetPumpModeSpanAsync(PumpSuspensionSpanKeys.OfDeviceEvent(suspend.LegacyId!), CancellationToken.None);
            if (was is not { } deleted || deleted.End != deleted.Start)
                continue;
            resumes.AddRange((await _repositories.DeviceEvents.GetKeyedTimelineAsync(
                    suspend.Timestamp, suspend.Timestamp, [DeviceEventType.PumpResume], storedBy: null, CancellationToken.None))
                .Where(e => e.Timestamp == suspend.Timestamp));
        }

        return [.. resumes.DistinctBy(e => e.Id).ExceptBy(stored.Select(e => e.Id), e => e.Id)];
    }

    /// <summary>
    /// Folds the stored events among <paramref name="deviceEventIds"/> as if they arrived now: against every stored
    /// event, where <see cref="ReplayPumpSuspensionsAsync"/> takes only those stored by the time they arrived.
    /// </summary>
    private async Task FoldPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin) =>
        await FoldPumpSuspensionsAsync(
            [.. await _repositories.DeviceEvents.GetByIdsAsync(deviceEventIds, CancellationToken.None)], origin, CancellationToken.None);

    /// <summary>
    /// Folds <paramref name="stored"/> as one upload, and gives the spans with the event each was changed by. Given
    /// <paramref name="storedBy"/>, only the events stored by then are folded again after them.
    /// <paramref name="rewriteSpans"/> is <see cref="BatchTreatment.RewritesItsSpan"/>.
    /// </summary>
    private async Task<(SpanState Spans, Dictionary<StateSpan, BatchTreatment> Sources, IReadOnlyList<RemovedPumpEvents.Uncovered> Freed)> FoldStoredAsync(
        List<V4Models.DeviceEvent> stored, DateTime? storedBy, bool rewriteSpans, CancellationToken ct)
    {
        var events = new List<(BatchTreatment Treatment, DeviceEventType Type)>(stored.Count);
        var arrivals = new Dictionary<int, DateTime>(stored.Count);
        var storedAs = new Dictionary<int, V4Models.DeviceEvent>(stored.Count);
        foreach (var (deviceEvent, index) in stored.Select((e, i) => (e, i)))
        {
            events.Add((Projected(deviceEvent, index, rewriteSpans), deviceEvent.EventType));
            (arrivals[index], storedAs[index]) = (deviceEvent.CreatedAt, deviceEvent);
        }

        var sources = new Dictionary<StateSpan, BatchTreatment>(ReferenceEqualityComparer.Instance);
        var (spans, freed) = await FoldPumpSuspensionsAsync(events, storedAs, arrivals, storedBy, sources, ct, uploaded: false);
        return (spans, sources, freed);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A suspension that ends at another's start is not written: the store ends it again where that one now starts. One
    /// whose own end does not move and falls before its new start keeps its length. An end the fold gave because a resume
    /// or the span was dated ahead, the resume's arrival or the span's own start (<see cref="PumpModeSpanClock.EndAt"/>),
    /// stands for no time the pump reported, so the first of the events after the start replaces it, or none.
    /// The events are written after the spans, on their own, so a run may find spans an earlier one moved: one that
    /// already starts where its suspend is about to be stays. An event whose time a person set keeps it
    /// (<see cref="V4Models.IPersonEditable"/>), so it moves no span.
    /// </remarks>
    public async Task MovePumpSuspensionsAsync(
        IReadOnlyCollection<V4Models.DeviceEvent> redated, WriteOrigin origin, CancellationToken ct = default)
    {
        var sent = redated.Where(V4Models.PumpSuspensionEvents.Reads)
            .GroupBy(e => (e.DataSource, LegacyId: LegacyIdCase.Stored(e.LegacyId)!))
            .ToDictionary(g => g.Key, g => RecordTime.AtMillisecond(g.Last().Timestamp));
        if (sent.Count == 0)
            return;

        var starts = new Dictionary<string, (DateTime From, DateTime To)>(StringComparer.Ordinal);
        var resumes = new Dictionary<DateTime, DateTime>();
        var arrivals = new HashSet<DateTime>();
        var moving = new HashSet<Guid>();
        foreach (var stored in await _repositories.DeviceEvents.GetByLegacyIdsAsync(sent.Keys.Select(k => k.LegacyId), ct))
        {
            var key = (stored.DataSource, LegacyIdCase.Stored(stored.LegacyId)!);
            if (!V4Models.PumpSuspensionEvents.Reads(stored) || !sent.TryGetValue(key, out var to))
                continue;
            var from = RecordTime.AtMillisecond(stored.Timestamp);
            if (((V4Models.IPersonEditable)stored).HoldsEdit(nameof(stored.Timestamp)))
                sent[key] = to = from;
            if (from == to)
                continue;
            moving.Add(stored.Id);
            if (stored.EventType == DeviceEventType.PumpResume)
            {
                resumes[from] = to;
                arrivals.UnionWith(new PumpModeSpanClock.Transition(stored.Timestamp, stored.CreatedAt).ReadAt.Where(at => at != from));
            }
            else
                foreach (var spanKey in PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(stored.LegacyId!)))
                    starts[spanKey] = (from, to);
        }

        if (starts.Count == 0 && resumes.Count == 0)
            return;

        DateTime? FirstAfter(DateTime start) => sent.Values.Where(at => at > start).Order().Cast<DateTime?>().FirstOrDefault();

        IReadOnlyList<StateSpan> spans = await _stateSpanService.GetStateSpansKeyedOrEndingAsync(
            StateSpanCategory.PumpMode, [.. starts.Keys], [], [], ct);
        if (resumes.Count > 0)
        {
            // By window: the read above finds a span by its end only when it starts no earlier than the first of the ends.
            var ends = resumes.Keys.Concat(arrivals).ToList();
            var ended = await _stateSpanService.GetStateSpansAroundAsync(
                StateSpanCategory.PumpMode, ends.Min().AddMilliseconds(-1), ends.Max(), [], 0, ct);
            spans = [.. spans.Concat(ended).DistinctBy(s => s.Id)];
        }

        var moved = new List<StateSpan>();
        foreach (var span in spans.Where(s =>
            s.OriginalId?.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal) == true))
        {
            var keyed = starts.TryGetValue(span.OriginalId!, out var own);
            if (keyed && own.To == span.StartTimestamp)
                continue;
            var start = keyed && own.From == span.StartTimestamp ? own.To
                : resumes.GetValueOrDefault(span.StartTimestamp, span.StartTimestamp);
            var end = span.EndTimestamp;
            if (end is { } ended && span.SupersededById is null)
                end = resumes.TryGetValue(ended, out var to) ? to
                    : arrivals.Contains(ended) || (ended == span.StartTimestamp && start != ended) ? FirstAfter(start)
                    : ended < start ? ended + (start - span.StartTimestamp)
                    : ended;
            // The pump delivered from a resume that is not moved, which the suspension now starts before.
            if (start < span.StartTimestamp
                && (await _repositories.DeviceEvents.GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [start], moving, storedBy: null, ct))
                    .Select(r => RecordTime.AtMillisecond(r.Timestamp)).FirstOrDefault(at => at < span.StartTimestamp && !(at > end)) is var resumed
                && resumed != default)
                end = resumed;
            if ((start, end) == (span.StartTimestamp, span.EndTimestamp))
                continue;
            (span.StartTimestamp, span.EndTimestamp) = (start, end);
            moved.Add(span);
        }

        if (moved.Count > 0)
            await _stateSpanService.UpdateStateSpansAsync(moved, origin, ct);
    }

    /// <summary>
    /// The stored suspends and resumes that <paramref name="sent"/>, about to be written, are written onto: each under the
    /// legacy id sent, of <paramref name="stored"/>, or else under the sync key sent.
    /// </summary>
    private async Task<IReadOnlyList<V4Models.DeviceEvent>> StoredPumpEventsAsync(
        IReadOnlyList<V4Models.DeviceEvent> sent, IEnumerable<V4Models.DeviceEvent> stored, CancellationToken ct)
    {
        var held = new List<V4Models.DeviceEvent>();
        var unmatched = new List<V4Models.DeviceEvent>();
        foreach (var deviceEvent in sent)
        {
            if (StoredUnder(stored, deviceEvent.LegacyId) is { } under)
                held.Add(under);
            else if (V4Models.PumpSuspensionEvents.Reads(deviceEvent) && !string.IsNullOrEmpty(deviceEvent.SyncIdentifier))
                unmatched.Add(deviceEvent);
        }

        if (unmatched.Count > 0)
            held.AddRange((await _repositories.DeviceEvents.FindUpsertTargetsAsync(unmatched, ct)).Select(e => e.Stored));
        return [.. held.Where(V4Models.PumpSuspensionEvents.Reads).DistinctBy(e => e.Id)];
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes onto <paramref name="held"/>, stored suspends and resumes. One that throws can
    /// have committed, and the same write sent again then finds nothing to change, so what it did is followed here.
    /// </summary>
    private async Task<T> FollowingPumpEventsAsync<T>(
        IReadOnlyCollection<V4Models.DeviceEvent> held, Func<Task<T>> write, WriteOrigin origin)
    {
        try
        {
            return await write();
        }
        catch when (held.Count > 0)
        {
            await FoldUncoveredAsync(await FollowPumpEventsAsync(held, now: null, origin), origin);
            throw;
        }
    }

    /// <summary>
    /// Moves what <paramref name="held"/>, suspends and resumes as they were before a write, gave the pump suspensions to where
    /// the write left each, and takes it back from one that is of another type since. A row keeps what a person set on it, so
    /// what was sent does not say where it is.
    /// </summary>
    /// <param name="held">The events before the write.</param>
    /// <param name="now">The events after it; read when null.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <returns>The time to fold again (<see cref="FoldUncoveredAsync"/>).</returns>
    /// <remarks>A failure is logged rather than thrown, as in <see cref="SettlePumpEventsAsync"/>: the events are written.</remarks>
    private async Task<IReadOnlyList<RemovedPumpEvents.Uncovered>> FollowPumpEventsAsync(
        IReadOnlyCollection<V4Models.DeviceEvent> held, IEnumerable<V4Models.DeviceEvent>? now, WriteOrigin origin)
    {
        if (held.Count == 0)
            return [];

        try
        {
            now ??= await _repositories.DeviceEvents.GetByLegacyIdsPastClampAsync(held.Select(e => e.LegacyId!), CancellationToken.None);
            var changed = held.Join(now.DistinctBy(e => e.Id), e => e.Id, e => e.Id, (was, stored) => (Was: was, Now: stored)).ToList();
            var uncovered = await MovePumpEventsAsync(
                [
                    .. changed.Where(e => e.Was.EventType == e.Now.EventType
                            && RecordTime.AtMillisecond(e.Was.Timestamp) != RecordTime.AtMillisecond(e.Now.Timestamp))
                        .Select(e => new RemovedPumpEvents.Moved(e.Was, e.Now.Timestamp)),
                ],
                origin, CancellationToken.None);
            await TakeBackRetypedPumpEventsAsync(
                [.. changed.Where(e => e.Was.EventType != e.Now.EventType).Select(e => e.Was)], origin);
            return uncovered;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions did not follow a change of pump events");
            return [];
        }
    }

    /// <remarks>A failure is logged rather than thrown, as in <see cref="SettlePumpEventsAsync"/>: the events are written.</remarks>
    private async Task FoldUncoveredAsync(IReadOnlyList<RemovedPumpEvents.Uncovered> uncovered, WriteOrigin origin)
    {
        try
        {
            if (uncovered.Count > 0)
                await SettleAsNoOneAsync(settling => settling._removedPumpEvents.FoldUncoveredAsync(
                    uncovered, ids => settling.FoldPumpEventsAsync(ids, origin), origin, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not folded again after pump events were moved");
        }
    }

    /// <summary>
    /// The treatment <paramref name="deviceEvent"/> was decomposed from, or is served as when a connector wrote it, under
    /// the legacy id its span is keyed to.
    /// </summary>
    private BatchTreatment Projected(V4Models.DeviceEvent deviceEvent, int index, bool rewritesItsSpan = true)
    {
        var treatment = LegacyTreatmentTables.ProjectDeviceEvent(deviceEvent);
        treatment.Id = deviceEvent.LegacyId;
        return new BatchTreatment(index, treatment, ClassifyTreatment(treatment), deviceEvent.CorrelationId ?? deviceEvent.Id)
        {
            AddedSpanSource = treatment.DataSource,
            RewritesItsSpan = rewritesItsSpan,
        };
    }

    /// <summary>
    /// Folds <paramref name="events"/>, and the stored events folded again after them
    /// (<see cref="StoredSuspensions"/>), over the pump-mode spans read for them all (<see cref="PumpSuspensionFold"/>).
    /// A stored resume folded again warns of nothing.
    /// </summary>
    /// <param name="events">The batch's suspend and resume events.</param>
    /// <param name="storedAs">The device event each of <paramref name="events"/> is stored as, by treatment index.</param>
    /// <param name="arrivals">When the server stored each event's device event, by treatment index.</param>
    /// <param name="storedBy">
    /// Given, only the events stored by then are folded again: a replay folds each upload against what was
    /// stored when it arrived.
    /// </param>
    /// <param name="sources">The treatment each span opened or changed belongs to.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="uploaded">Whether the writer sent <paramref name="events"/>, and did not only cause stored ones to be folded again.</param>
    /// <returns>The spans, and the time they no longer cover, to fold again with <see cref="FoldUncoveredAsync"/> once they are written.</returns>
    private async Task<(SpanState Spans, IReadOnlyList<RemovedPumpEvents.Uncovered> Freed)> FoldPumpSuspensionsAsync(
        List<(BatchTreatment Treatment, DeviceEventType Type)> events,
        IReadOnlyDictionary<int, V4Models.DeviceEvent> storedAs,
        IReadOnlyDictionary<int, DateTime> arrivals,
        DateTime? storedBy,
        Dictionary<StateSpan, BatchTreatment> sources,
        CancellationToken ct,
        bool uploaded = true)
    {
        var stored = await StoredSuspensionsAsync(events, storedAs, storedBy, ct);
        var batch = events
            .Select(e => (e.Treatment, Transition: TransitionOf(
                e.Treatment, e.Type, arrivals.TryGetValue(e.Treatment.Index, out var arrival) ? arrival : null)))
            .ToList();
        foreach (var (treatment, transition) in batch)
            stored.Owners[transition] = treatment;

        var spans = await PreloadSpansAsync(batch.Select(e => e.Transition.Clock), ct);
        if (stored.FoldedAgain.Count > 0)
        {
            // A resume folded again may have ended spans outside the window read around the batch.
            await PumpSuspensionFold.ReadSpansAsync(
                _stateSpanService, spans, [],
                [.. batch.Concat(stored.FoldedAgain).SelectMany(e => e.Transition.Clock.Ends).Distinct()],
                [.. batch.Select(e => e.Transition).OfType<PumpTransition.Suspend>().Select(s => s.At).Distinct()], ct);
        }

        await stored.ReadResumesPastSuspendsAsync([.. batch.Select(e => e.Transition)], spans, ct);
        await stored.ReadStatusesAroundAsync([.. batch.Select(e => e.Transition)], spans, ct);
        var transitions = batch.Concat(stored.FoldedAgain)
            .OrderBy(e => e.Treatment.Treatment.Mills).ThenBy(e => e.Treatment.Index)
            .Select(e => e.Transition)
            .ToList();
        var fold = await PumpSuspensionFold.OpenAsync(spans, transitions, stored, _ => null, ct);
        foreach (var folded in fold.FoldAll())
        {
            var owner = stored.Owners[folded.By];
            foreach (var span in folded.Ended)
                sources.TryAdd(span, owner);
            if (folded.Opened is { } opened)
            {
                sources[opened] = owner;
                opened.OpenedFromRecordAt = folded.By is PumpTransition.Suspend suspend && (!uploaded || suspend.OnlyInsideACut) ? suspend.Clock.At : null;
            }
            if (folded.Unmatched && stored.FoldedAgain.All(e => e.Transition != folded.By))
                Logger.LogWarning(
                    "Pump Resume {LegacyId} but no open PumpMode/Suspended StateSpan to close",
                    owner.Treatment.Id);
        }

        foreach (var span in fold.EndRepeated())
            sources.TryAdd(span, batch[^1].Treatment);
        return (spans, stored.Freed());
    }

    /// <summary>
    /// The stored suspends and resumes around a batch. A stored resume at the first date after an event of the batch
    /// is folded again (<see cref="PumpFoldSuccessors"/>), so it ends a late suspend before it. A stored suspend is
    /// not, unless a late resume cuts the suspension that covered it: its span is stored, or a person deleted it, and
    /// the store ends a late suspension at it.
    /// </summary>
    /// <param name="decomposer">Reads the events and projects them back to treatments.</param>
    /// <param name="batch">The ids of the batch's events, which <paramref name="timeline"/> holds.</param>
    /// <param name="timeline">The events read around the batch.</param>
    /// <param name="storedBy">Given, only the events stored by then are read.</param>
    private sealed class StoredSuspensions(
        TreatmentDecomposer decomposer, IReadOnlyCollection<Guid> batch, IReadOnlyList<V4Models.DeviceEvent> timeline,
        DateTime? storedBy) : IPumpTransitionRecords
    {
        /// <summary>The stored resumes folded again.</summary>
        public List<(BatchTreatment Treatment, PumpTransition Transition)> FoldedAgain { get; } = [];

        /// <summary>
        /// The stored suspends next after the suspends of the batch at a date, when no other record is stored at theirs.
        /// </summary>
        public Dictionary<DateTime, List<V4Models.DeviceEvent>> NextSuspends { get; } = [];

        private readonly Dictionary<PumpTransition.Suspend, PumpModeSpanClock.Transition> _storedResumes = [];

        /// <summary>
        /// The treatment of the batch the spans of each transition belong to: its own, or, for a stored event folded
        /// again, the one that made it fold.
        /// </summary>
        public Dictionary<PumpTransition, BatchTreatment> Owners { get; } = [];

        public IReadOnlyCollection<PumpModeSpanClock.Transition> Resumes { get; } =
            [.. timeline.Where(e => e.EventType == DeviceEventType.PumpResume).Select(ClockOf)];

        public IReadOnlyCollection<DateTime> Suspends { get; } =
            [.. timeline.Where(e => e.EventType == DeviceEventType.PumpSuspend).Select(e => e.Timestamp)];

        public IReadOnlyCollection<ResumedRun> ResumedRuns { get; private set; } = [];

        public IReadOnlySet<StateSpan> EndedByAStatus { get; private set; } = new HashSet<StateSpan>();

        /// <remarks>None: an event repeats no state.</remarks>
        public IReadOnlySet<StateSpan> Repeated { get; } = new HashSet<StateSpan>();

        /// <summary>The time a cut of each of <see cref="EndedByAStatus"/> frees, once folded.</summary>
        public IReadOnlyList<RemovedPumpEvents.Uncovered> Freed() =>
            [.. _statusEnds.Where(e => e.Key.EndTimestamp < e.Value).Select(e => new RemovedPumpEvents.Uncovered(e.Key.EndTimestamp!.Value, e.Value))];

        private readonly Dictionary<StateSpan, DateTime> _statusEnds = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Reads <see cref="EndedByAStatus"/> and <see cref="ResumedRuns"/> around each resume of
        /// <paramref name="transitions"/>, the batch's, that is dated inside a suspension that ended and that a fold opened: the
        /// source of any other reports its end too. Also the runs around each suspend with no resume event next after it: the
        /// status that ended such a run is stored, and does not fold again to end the suspension the suspend opens.
        /// </summary>
        public async Task ReadStatusesAroundAsync(IReadOnlyCollection<PumpTransition> transitions, SpanState spans, CancellationToken ct)
        {
            var pumpModes = spans[StateSpanCategory.PumpMode];
            var resumes = transitions.OfType<PumpTransition.Resume>().ToList();
            var cut = pumpModes.Where(s => PumpModeSpanClock.EndedSuspension(s) && PumpSuspensionSpanKeys.IsOfAFold(s)
                && resumes.Any(r => PumpSuspensionFold.IsInside(r, s))).ToList();
            var inside = resumes.Where(r => cut.Any(s => PumpSuspensionFold.IsInside(r, s))).ToList();
            var unended = transitions.OfType<PumpTransition.Suspend>()
                .Where(s => timeline.Where(e => ClockOf(e).At > s.At).MinBy(e => e.Timestamp)?.EventType != DeviceEventType.PumpResume)
                .ToList();
            if (inside.Count == 0 && unended.Count == 0)
                return;

            var snapshots = decomposer._pumpSnapshots;
            var delivering = (await snapshots.GetFirstDeliveringAfterAsync(
                    [.. inside.Concat<PumpTransition>(unended).Select(t => t.At).Distinct()], [], storedBy, ct))
                .OrderBy(p => p.Timestamp).ToList();
            // Those with one delivering status next after them are in one run, or in none. With no such status none is ended.
            var lastBeforeADelivering = unended
                .GroupBy(s => delivering.FirstOrDefault(p => p.Timestamp > s.At)?.Id).Where(g => g.Key is not null)
                .Select(g => g.Max(s => s.At));
            var sent = new List<DateTime>();
            foreach (var at in inside.Select(r => r.At).Concat(lastBeforeADelivering).Distinct())
            {
                if ((await snapshots.GetNearestReportingAsync(at, after: null, storedBy, ct)).FirstOrDefault() is { } before
                    && V4Models.PumpSnapshotSuspension.SaysSuspended(before) == true)
                    sent.Add(before.Timestamp);
            }

            ResumedRuns = await ResumedRun.ReadAsync(
                snapshots, decomposer._stateSpanService, sent,
                (from, through) => decomposer._repositories.DeviceEvents.GetKeyedTimelineAsync(
                    from, through, [DeviceEventType.PumpResume], storedBy, ct),
                spans, storedBy, ct);
            if (inside.Count == 0)
                return;

            Guid[] openerIds = [.. cut.Select(PumpModeFolder.OpenerId).OfType<Guid>()];
            var openers = (openerIds.Length == 0 ? [] : await snapshots.GetByIdsPastClampAsync(openerIds, ct)).ToDictionary(p => p.Id);
            PumpModeSpanClock.Transition? OpenerOf(StateSpan span) =>
                PumpModeFolder.OpenerId(span) is { } id && openers.TryGetValue(id, out var opener) ? PumpModeFolder.TransitionOf(opener) : null;

            List<PumpModeSpanClock.Transition> resumed =
            [
                .. delivering.Select(PumpModeFolder.TransitionOf),
                .. ResumedRuns.Select(r => r.Delivering).OfType<PumpModeSpanClock.Transition>(),
            ];
            var ended = cut.ToLookup(s => resumed.Any(e => e.Ended(s, OpenerOf(s))));
            var expiries = await new ExpiredSuspensions(snapshots, decomposer._stateSpanService, storedBy)
                .EndsAroundAsync(inside, ended[false], OpenerOf, ct);
            var byStatus = ended[true].Concat(ended[false].Where(s => expiries.Any(e => e.Ended(s, OpenerOf(s))))).ToList();
            var byAPerson = byStatus.Count == 0
                ? new HashSet<Guid>()
                : await decomposer._stateSpanService.GetEndedByAPersonAsync([.. byStatus.Select(s => s.RecordId).OfType<Guid>()], ct);
            foreach (var span in byStatus.Where(s => !(s.RecordId is { } id && byAPerson.Contains(id))))
                _statusEnds[span] = span.EndTimestamp!.Value;
            EndedByAStatus = _statusEnds.Keys.ToHashSet<StateSpan>(ReferenceEqualityComparer.Instance);
        }

        /// <remarks>
        /// Of the batch's transitions only. The timeline reaches the first event after the batch, which may be a
        /// suspend repeated during the suspension. It also reads when the timeline holds the resume: one read a batch
        /// costs less than telling that case apart.
        /// </remarks>
        public async Task<IReadOnlyCollection<PumpModeSpanClock.Transition>> ResumesAfterAsync(
            IReadOnlyCollection<PumpTransition> inside, IReadOnlyCollection<DateTime> movedStarts, CancellationToken ct)
        {
            var after = inside.Where(t => FoldedAgain.All(e => e.Transition != t)).Select(t => t.At).ToList();
            return after.Count == 0 ? [] : await FirstResumesAfterAsync([.. after, .. movedStarts], ct);
        }

        private async Task<IReadOnlyCollection<PumpModeSpanClock.Transition>> FirstResumesAfterAsync(
            IReadOnlyCollection<DateTime> after, CancellationToken ct)
        {
            var read = await decomposer._repositories.DeviceEvents.GetFirstKeyedAfterAsync(
                DeviceEventType.PumpResume, after, batch, storedBy, ct);
            return [.. read.Select(ClockOf)];
        }

        /// <remarks>Of a suspend after the resume event inside a run, the status that ended the run.</remarks>
        public PumpModeSpanClock.Transition? StoredResumeOf(PumpTransition.Suspend suspend) =>
            _storedResumes.TryGetValue(suspend, out var resume) ? resume
                : ResumedRuns.FirstOrDefault(r => r.Resume.At <= suspend.At && r.End?.At > suspend.At)?.End;

        /// <summary>
        /// Reads what <see cref="StoredResumeOf"/> answers, for the suspends of <paramref name="transitions"/>, the
        /// batch's, before <see cref="NextSuspends"/> with no span in <paramref name="spans"/> that can end them. One
        /// followed by another transition of the batch before that resume is left to it.
        /// </summary>
        public async Task ReadResumesPastSuspendsAsync(
            IReadOnlyCollection<PumpTransition> transitions, SpanState spans, CancellationToken ct)
        {
            var pumpModes = spans[StateSpanCategory.PumpMode];
            bool CanEnd(V4Models.DeviceEvent next)
            {
                var forms = PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(next.LegacyId!));
                return pumpModes.Any(s => s.OriginalId is { } key && forms.Contains(key) && s.EndTimestamp != s.StartTimestamp);
            }

            var late = transitions.OfType<PumpTransition.Suspend>()
                .Where(s => NextSuspends.TryGetValue(s.At, out var next) && !next.Any(CanEnd))
                .ToList();
            if (late.Count == 0)
                return;

            var resumes = await FirstResumesAfterAsync([.. late.Select(s => s.At).Distinct()], ct);
            foreach (var suspend in late)
            {
                var first = resumes.Where(r => r.At > suspend.At).OrderBy(r => r.At)
                    .Cast<PumpModeSpanClock.Transition?>().FirstOrDefault();
                if (first is { } resume && !transitions.Any(t => t.At > suspend.At && t.At <= resume.At))
                    _storedResumes[suspend] = resume;
            }

            // The window read around the batch holds only so many spans after it, and a suspension past them may be the
            // one that ends a late suspend.
            if (_storedResumes.Count > 0
                && pumpModes.Count(s => s.StartTimestamp > transitions.Max(t => t.At)) >= PumpModeSpanClock.FollowingRead)
                await PumpSuspensionFold.ReadSpansAsync(
                    decomposer._stateSpanService, spans, [], [], [.. _storedResumes.Keys.Select(s => s.At).Distinct()], ct);
        }

        /// <remarks>By the spans' own events, since the suspension that covered them may be outside the window read.</remarks>
        public async Task<IReadOnlyCollection<StateSpan>> MovedAsync(IReadOnlyCollection<StateSpan> spans, CancellationToken ct)
        {
            var opened = spans
                .Where(s => s.OriginalId?.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal) == true)
                .ToList();
            if (opened.Count == 0)
                return [];

            var read = await decomposer._repositories.DeviceEvents.GetByLegacyIdsPastClampAsync(
                opened.Select(s => s.OriginalId![PumpSuspensionSpanKeys.DeviceEventPrefix.Length..]), ct);
            return MovedOf(opened, [.. read]);
        }

        private static List<StateSpan> MovedOf(IEnumerable<StateSpan> spans, IReadOnlyCollection<V4Models.DeviceEvent> events) =>
            [.. spans.Where(s => events.Any(e => e.EventType == DeviceEventType.PumpSuspend && ClockOf(e).At < s.StartTimestamp
                && e.LegacyId is { } id && s.OriginalId is { } key
                && PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(id)).Contains(key)))];

        /// <remarks>
        /// It asks which spans are held before the fold, since opening one the store then refuses would end the
        /// suspension before it, and would answer the upload as one that saved nothing.
        /// </remarks>
        public async Task<SuspendsInsideCuts> SuspendsInsideAsync(
            IReadOnlyCollection<PumpSuspensionCut> cuts, IReadOnlyCollection<StateSpan> startingAtACutEnd,
            IReadOnlyCollection<PumpTransition.Suspend> unheld, CancellationToken ct)
        {
            var from = startingAtACutEnd.Count == 0 ? cuts.Min(c => c.By.At) : cuts.Min(c => c.Suspension.StartTimestamp);
            var through = cuts.Select(c => c.Until).Concat(startingAtACutEnd.Select(s => s.EndTimestamp!.Value)).Max();
            var read = await decomposer._repositories.DeviceEvents.GetKeyedTimelineAsync(
                from, through, [DeviceEventType.PumpSuspend], storedBy, ct);
            var moved = MovedOf(startingAtACutEnd, read);
            List<(DateTime From, DateTime Until, PumpTransition.Resume By)> uncovered =
            [
                .. cuts.Select(c => (c.By.At, c.Until, c.By)),
                .. moved.Select(s => (
                    s.StartTimestamp, s.EndTimestamp!.Value,
                    cuts.Where(c => c.Until == s.StartTimestamp).Select(c => c.By).MaxBy(r => r.At)!)),
            ];
            var inside = new List<(PumpTransition.Suspend Suspend, PumpTransition.Resume By)>();
            foreach (var suspend in read.Where(e => !batch.Contains(e.Id)))
            {
                var at = ClockOf(suspend).At;
                if (uncovered.Where(c => c.From <= at && at < c.Until).Select(c => c.By).MaxBy(r => r.At) is { } by)
                    inside.Add((SuspendOf(decomposer.Projected(suspend, FoldedAgainIndex), suspend.CreatedAt, onlyInsideACut: true), by));
            }

            if (inside.Count == 0)
                return SuspendsInsideCuts.None with { Moved = moved };

            var (held, deleted) = await HeldSpansAsync(inside.Select(s => s.Suspend).Concat(unheld), ct);
            var movedKeys = moved.Select(s => s.OriginalId!).ToHashSet(StringComparer.Ordinal);
            inside.RemoveAll(s => KeyedIn(held, s.Suspend) && !KeyedIn(movedKeys, s.Suspend));
            foreach (var (suspend, by) in inside)
                Owners[suspend] = Owners[by];
            return new([.. inside.Select(s => s.Suspend)], unheld.Where(s => KeyedIn(deleted, s)).ToHashSet(), moved);
        }

        /// <remarks>None: a resume event names no prior.</remarks>
        public Task<IReadOnlySet<PumpTransition.Resume>> WithCorrectedPriorAsync(
            IReadOnlyCollection<PumpTransition.Resume> resumes, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<PumpTransition.Resume>>(new HashSet<PumpTransition.Resume>());

        public async Task<IReadOnlySet<PumpTransition.Suspend>> WithDeletedSpanAsync(
            IReadOnlyCollection<PumpTransition.Suspend> suspends, CancellationToken ct)
        {
            var deleted = (await HeldSpansAsync(suspends, ct)).DeletedByUser;
            return suspends.Where(s => KeyedIn(deleted, s)).ToHashSet();
        }

        private static bool KeyedIn(IReadOnlySet<string> keys, PumpTransition.Suspend suspend) =>
            PumpSuspensionSpanKeys.LookupForms(suspend.Key).Any(keys.Contains);

        private Task<HeldLegacyIds> HeldSpansAsync(IEnumerable<PumpTransition.Suspend> suspends, CancellationToken ct) =>
            new StateSpanLegacyKeys(decomposer._contexts, Enum.GetNames<StateSpanCategory>())
                .GetHeldLegacyIdsAsync([.. suspends.SelectMany(s => PumpSuspensionSpanKeys.LookupForms(s.Key))], ct);

        private static PumpModeSpanClock.Transition ClockOf(V4Models.DeviceEvent stored) => new(stored.Timestamp, stored.CreatedAt);
    }

    /// <summary>Reads the <see cref="StoredSuspensions"/> of <paramref name="events"/> in one query.</summary>
    private async Task<StoredSuspensions> StoredSuspensionsAsync(
        List<(BatchTreatment Treatment, DeviceEventType Type)> events,
        IReadOnlyDictionary<int, V4Models.DeviceEvent> storedAs,
        DateTime? storedBy,
        CancellationToken ct)
    {
        Guid[] ids = [.. storedAs.Values.Select(e => e.Id)];
        var batch = events
            .Select(e => (e.Treatment, Stored: storedAs.GetValueOrDefault(e.Treatment.Index)))
            .Where(e => e.Stored is not null)
            .DistinctBy(e => e.Stored!.Id)
            .ToDictionary(e => e.Stored!.Id, e => (e.Treatment, Stored: e.Stored!));
        if (batch.Count == 0)
            return new(this, ids, [], storedBy);

        var timeline = await _repositories.DeviceEvents.GetKeyedTimelineAsync(
            batch.Values.Min(e => e.Stored.Timestamp), batch.Values.Max(e => e.Stored.Timestamp), V4Models.PumpSuspensionEvents.Types,
            storedBy, ct);
        var stored = new StoredSuspensions(this, ids, timeline, storedBy);
        var successors = PumpFoldSuccessors.Of(batch.Values.Select(e => e.Stored), timeline).Values;
        foreach (var next in successors.GroupBy(s => s.Follows.Timestamp)
            .Where(g => g.All(s => s.Successor.EventType == DeviceEventType.PumpSuspend)))
            stored.NextSuspends[RecordTime.AtMillisecond(next.Key)] = [.. next.Select(s => s.Successor)];
        foreach (var (successor, follows) in successors.Where(s => s.Successor.EventType == DeviceEventType.PumpResume))
        {
            var treatment = Projected(successor, FoldedAgainIndex);
            var transition = TransitionOf(treatment, successor.EventType, successor.CreatedAt);
            stored.FoldedAgain.Add((treatment, transition));
            stored.Owners[transition] = batch[follows.Id].Treatment;
        }

        return stored;
    }

    /// <summary>
    /// The index of a stored event folded again: below every treatment of the batch, so it folds before the
    /// batch's events at its time.
    /// </summary>
    private const int FoldedAgainIndex = -1;

    /// <summary>A suspend or resume event's transition, judged against when its device event was stored.</summary>
    private static PumpTransition TransitionOf(BatchTreatment batched, DeviceEventType type, DateTime? arrivedAt) =>
        type == DeviceEventType.PumpSuspend
            ? SuspendOf(batched, arrivedAt)
            : new PumpTransition.Resume(new(batched.Start, arrivedAt));

    /// <remarks>An event reports a new suspension even while one is open, and an edit can move its time.</remarks>
    private static PumpTransition.Suspend SuspendOf(BatchTreatment batched, DateTime? arrivedAt, bool onlyInsideACut = false)
    {
        var clock = new PumpModeSpanClock.Transition(batched.Start, arrivedAt);
        return new(clock)
        {
            Key = PumpSuspensionSpanKeys.OfDeviceEvent(batched.Treatment.Id!),
            Source = batched.AddedSpanSource,
            ArrivedAt = clock.ArrivedAt,
            MayMove = batched.RewritesItsSpan,
            KeepsStoredSource = batched.Edits,
            OnlyInsideACut = onlyInsideACut,
        };
    }

    /// <summary>
    /// Builds every model one treatment decomposes into, adding them to <paramref name="models"/> only
    /// once all are built, so a treatment refused for its data adds none.
    /// </summary>
    private void Build(
        BatchTreatment batched,
        IReadOnlyDictionary<int, Guid?> devices,
        IPatientDeviceLinks links,
        StoredRows stored,
        IReadOnlyDictionary<string, Guid> storedCorrelations,
        IReadOnlyDictionary<string, MealCarbs> mealCarbs,
        IReadOnlyDictionary<string, LeftCarbs> leftCarbs,
        BatchModels models)
    {
        var (_, treatment, c, correlationId) = batched;
        var id = treatment.Id;
        var isStored = id is not null && storedCorrelations.ContainsKey(id);
        var deviceId = devices.GetValueOrDefault(batched.Index);
        var patientDeviceId = links.Resolve(deviceId, treatment.Mills);
        var edit = batched.Edits;
        // A split's new half takes the key of a meal row the clamp shows only, wherever the half lies.
        ((string? DataSource, string? SyncIdentifier)? Key, string? From) AddedKey(DateTime? recency) =>
            stored.SyncKeyOfAddedPart(id, recency, treatment.DataSource, edit) is { } sibling ? (sibling, id)
            : edit && treatment.PreBolusMealId is { Length: > 0 } mealId
                ? (stored.SyncKeyOfAddedPartFromShownRows(mealId, treatment.DataSource, edit), mealId)
            : (null, id);

        // The suspension fold opens its span with no end, so the writer reads it.
        batched.AddedSpanSource = AddedKey(recency: null).Key is { } openKey ? openKey.DataSource : treatment.DataSource;

        void TakeKey(V4Models.IV4Record model, (string? DataSource, string? SyncIdentifier)? key, string? from)
        {
            if (key is not { } taken)
                return;

            var sent = KeyHeldBy(model);
            SetKey(model, taken);
            if (id is not null && stored.HidesKey(from!, taken))
                models.HiddenKeys[(model.GetType(), id)] = new(KeyHeldBy(model), sent);
        }

        // A stored part keeps its key in an edit, which the claiming upsert would otherwise give the upload's;
        // a part written before the window keeps the key of a row the writer's history clamp hides too.
        void TakeStoredOrAddedKey<TRecord>(TRecord model) where TRecord : V4Models.IV4Record
        {
            var recency = model is V4Models.ProfileActivation activated ? activated.EndTimestamp : batched.Start;
            if (stored.KeyOf<TRecord>(id, recency) is { } storedKey)
            {
                if (edit)
                    TakeKey(model, storedKey, id);
            }
            else
                TakeAddedKey(model, recency);
        }

        void TakeAddedKey(V4Models.IV4Record model, DateTime? recency)
        {
            var (key, from) = AddedKey(recency);
            TakeKey(model, key, from);
        }

        // A re-resolution that has since become ambiguous cannot displace the stored link.
        T Attributed<T>(T model, IEnumerable<T> storedRows, Action<T, Guid?> setDevice)
            where T : V4Models.IV4Record, V4Models.IDeviceAttributed
        {
            setDevice(model, deviceId);
            model.PatientDeviceId = patientDeviceId ?? StoredUnder(storedRows, id)?.PatientDeviceId;
            return model;
        }

        // Reads make a dose a Combo Bolus while an extended part of another upload is served on it. Kept on the dose, the
        // type would go upstream, where Nightscout up to 15.0.6 takes it for that upload: one time and one type.
        var keepsEventType = c.KeepsUploadedEventType && ExtendedPartScope.Of(id) is null;

        var partTakenAway = c.Extended is null && StoredUnder(stored.Of<V4Models.TempBasal>(), id) is { ExtendedBolusRate: not null } storedPart
            ? storedPart
            : null;

        V4Models.Bolus? bolus = null;
        if (c.Writes<V4Models.Bolus>())
        {
            bolus = Mapped(() => MapToBolus(treatment, correlationId, keepsEventType));
            if (IsAlgorithmBolus(treatment))
            {
                bolus.Kind = V4Models.BolusKind.Algorithm;
                bolus.Automatic = true;
            }
            var storedBolus = StoredUnder(stored.Of<V4Models.Bolus>(), id);
            if (edit && storedBolus is not null)
            {
                if (c.Extended is null)
                    KeepStoredDelivery(bolus, treatment, storedBolus);
                bolus.PumpRecordId = UploadedPumpFields.RecordIdAfterEdit(treatment, storedBolus.AdditionalProperties, storedBolus.PumpRecordId);
            }
            bolus.InsulinContext = AapsInsulin.KeepUnlessChanged(bolus.InsulinContext, storedBolus?.InsulinContext);
            if (c.Extended is null)
            {
                BolusUploadedFields.MarkTakenAway(bolus, storedBolus);
                if (partTakenAway is not null)
                    BolusUploadedFields.MarkPartTakenAway(bolus, partTakenAway);
            }
            Attributed(bolus, stored.Of<V4Models.Bolus>(), (m, d) => m.DeviceId = d);
            TakeStoredOrAddedKey(bolus);
        }

        V4Models.CarbIntake? carbs = null;
        V4Models.CarbIntake? unkeyedMeal = null;
        StoredCarbIntake? mealRow = null;
        if (c.Writes<V4Models.CarbIntake>())
        {
            carbs = Mapped(() => MapToCarbIntake(treatment, correlationId, keepsEventType));
            if (c.Extended is null && treatment.Insulin is not > 0 && StoredUnder(stored.Of<V4Models.CarbIntake>(), id) is { } before)
                carbs.AdditionalProperties = UploadedLength.SettleOver(carbs.AdditionalProperties, before.AdditionalProperties);
            if (bolus is null && partTakenAway is not null && treatment.LengthInMilliseconds is not > 0)
                carbs.AdditionalProperties = UploadedLength.WithoutPart(carbs.AdditionalProperties);
            var besideHidden = HiddenMealCarbsScope.HoldsKey(id);
            if (stored.KeyOf<V4Models.CarbIntake>(id, batched.Start) is { } storedCarbs)
            {
                if (edit)
                    TakeKey(carbs, storedCarbs, id);
            }
            else if (!(isStored && mealCarbs.ContainsKey(id!)))
                TakeAddedKey(carbs, batched.Start);
            if (id is not null && (models.CarbsTakenBack.Contains(id) || (leftCarbs.TryGetValue(id, out var left) && IsOneOf(left.MayBeSent, carbs))))
                carbs = null;
            else if (isStored && (besideHidden || StoredUnder(stored.Of<V4Models.CarbIntake>(), id) is null) && mealCarbs.GetValueOrDefault(id!) is { Record: var meal } paired)
            {
                // Without a bolus the treatment is these carbs alone, which its id then names.
                var staysUnkeyed = string.IsNullOrEmpty(meal.LegacyId)
                    && (besideHidden || (!paired.OfBolusWriter && bolus is not null
                        && (Uploaded || UpstreamEditOf(treatment) is not null)));
                // The keys of carbs the clamp hides are not the writer's to read: the write names their row, or
                // reaches them by its own legacy id when they are stored under it.
                if (paired.Hidden || staysUnkeyed)
                {
                    if (meal.LegacyId != id)
                        mealRow = paired.Stored;
                    if (staysUnkeyed)
                        carbs.LegacyId = null;
                }
                else
                {
                    if (string.IsNullOrEmpty(meal.LegacyId))
                        unkeyedMeal = meal;
                    carbs.LegacyId = string.IsNullOrEmpty(meal.LegacyId) ? id : meal.LegacyId;
                    if (!string.IsNullOrEmpty(meal.SyncIdentifier))
                        carbs.SyncIdentifier = meal.SyncIdentifier;
                    if (edit)
                        SetKey(carbs, (meal.DataSource, meal.SyncIdentifier));
                }
            }
        }

        [return: NotNullIfNotNull(nameof(model))]
        TRecord? Added<TRecord>(TRecord? model) where TRecord : class, V4Models.IV4Record
        {
            if (model is null)
                return model;

            TakeStoredOrAddedKey(model);
            return model;
        }

        var bgCheck = Added(c.Writes<V4Models.BGCheck>() ? Mapped(() => MapToBGCheck(treatment, correlationId)) : null);
        // Parts named apart are served with the notes under the legacy id they share, so one under their own id would
        // be a treatment of its own, and the one that id finds.
        var apart = PartsApartScope.Of(id);
        var writesNote = c.Writes<V4Models.Note>() && !(apart is not null && (carbs is not null || c.Writes<V4Models.BolusCalculation>()));
        var note = Added(writesNote ? Mapped(() => MapToNote(treatment, correlationId, c.IsAnnouncement)) : null);
        if (note is not null && StoredUnder(stored.Of<V4Models.Note>(), id) is { } noted)
            note.AdditionalProperties = UploadedLength.SettleOver(note.AdditionalProperties, noted.AdditionalProperties);
        var calculation = Added(c.Writes<V4Models.BolusCalculation>() ? Mapped(() => MapToBolusCalculation(treatment, correlationId)) : null);
        if (calculation is not null)
        {
            var carbsAreUnread = treatment.UnreadDoses.HasFlag(UnreadDoses.Carbs);
            var held = apart?.Calculation ?? StoredUnder(stored.Of<V4Models.BolusCalculation>(), id);
            if (apart?.Calculation is { } own)
            {
                calculation.LegacyId = own.LegacyId;
                if (edit)
                    SetKey(calculation, KeyHeldBy(own));
            }
            if (carbsAreUnread || (treatment.CarbsAreTakenAway && treatment.Carbs is null))
                calculation.CarbInput = held?.CarbInput;
            // The dose that was added to it is served without them.
            else if (treatment.Carbs is null && bolus is not null)
                calculation.CarbInput = apart?.StatesCarbs;
            // Those of a calculation named apart that did not change are still stored with its dose.
            var givesCarbs = treatment.Carbs is > 0 && apart?.StatesCarbs != treatment.Carbs;
            if (!c.Writes<V4Models.CarbIntake>() && !SwitchedOffRecords.Types.Contains(typeof(V4Models.CarbIntake))
                && (givesCarbs || ((carbsAreUnread || treatment.Carbs is > 0) && held is not null && CalculationCarbs.AreItsOwn(held))))
                CalculationCarbs.Mark(calculation);
            // v1 has no field for the whole recommendation, so a client that sends the parts back as served did not change it.
            if (held is not null
                && treatment.InsulinRecommendationForCarbs == held.InsulinRecommendationForCarbs
                && treatment.InsulinRecommendationForCorrection == held.InsulinRecommendationForCorrection)
                calculation.InsulinRecommendation = held.InsulinRecommendation;
        }
        var deviceEvent = c.Writes<V4Models.DeviceEvent>()
            ? Added(Attributed(Mapped(() => MapToDeviceEvent(treatment, correlationId, c.ParsedDeviceEventType)), stored.Of<V4Models.DeviceEvent>(), (m, d) => m.DeviceId = d))
            : null;

        V4Models.TempBasal? tempBasal = null;
        if (c.Writes<V4Models.TempBasal>())
        {
            var storedTempBasal = StoredUnder(stored.Of<V4Models.TempBasal>(), id);
            tempBasal = Added(Attributed(
                Mapped(() => c.Extended is { } extended
                    ? MapToExtendedBolus(treatment, extended, correlationId)
                    : MapToTempBasal(treatment, correlationId, storedTempBasal)),
                stored.Of<V4Models.TempBasal>(), (m, d) => m.DeviceId = d));
            if (c.Extended is null)
                SettleAgainstStored(tempBasal, treatment, storedTempBasal);
            else if (ExtendedPartScope.Of(id) is { } part)
            {
                tempBasal.LegacyId = part.LegacyId;
                tempBasal.PatientDeviceId ??= part.PatientDeviceId;
                if (edit)
                    SetKey(tempBasal, (part.DataSource, part.SyncIdentifier));
                else if (!string.IsNullOrEmpty(part.SyncIdentifier))
                    tempBasal.SyncIdentifier = part.SyncIdentifier;
            }
            if (edit && storedTempBasal is not null)
                tempBasal.PumpRecordId = UploadedPumpFields.RecordIdAfterEdit(
                    treatment, storedTempBasal.AdditionalProperties, storedTempBasal.PumpRecordId);
        }

        // It holds insulin and carbs, so only a record of the treatments category keeps it, one per treatment.
        if (new V4Models.IV4Record?[] { calculation, bolus, carbs, c.Extended is null ? null : tempBasal }.FirstOrDefault(r => r is not null) is { } keeper)
            keeper.AdditionalProperties = UploadedBolusCalc.AddTo(keeper.AdditionalProperties, treatment);

        var activation = c.Writes<V4Models.ProfileActivation>()
            ? Added(Attributed(Mapped(() => BuildProfileActivation(treatment, correlationId)), stored.Of<V4Models.ProfileActivation>(), (m, d) => m.DeviceId = d))
            : null;
        if (activation?.Snapshot is { } snapshot)
        {
            snapshot.Insulin = AapsInsulin.KeepUnlessChanged(
                snapshot.Insulin, StoredUnder(stored.Of<V4Models.ProfileActivation>(), id)?.Snapshot?.Insulin);
        }
        var span = BuildSpan(treatment, c);
        LeaveAnnouncementToOne();
        if (span is not null)
        {
            var category = span.Category.ToString();
            if (edit && id is not null && stored.HoldsSpan(id))
                span.Source = stored.SourceOfSpan(id);
            else if (id is null || stored.SpanKeys.GetValueOrDefault(id)?.Contains(category) != true)
            {
                var (key, from) = AddedKey(span.EndTimestamp);
                span.Source = key is { } taken ? taken.DataSource : treatment.DataSource;
                if (id is not null && key is not null && stored.HidesSource(from!, span.Source))
                    models.HiddenKeys[(typeof(StateSpan), id)] = new((span.Source, null), (treatment.DataSource, null));
            }
        }

        if (bolus is not null) models.Boluses.Add(bolus);
        if (carbs is not null && mealRow is { } row)
            models.MealCarbsByRow.Add((row, carbs));
        else if (carbs is not null)
        {
            models.CarbIntakes.Add(carbs);
            models.FoodLines[correlationId] = treatment;
        }
        if (unkeyedMeal is not null)
        {
            unkeyedMeal.LegacyId = id;
            models.UnkeyedMealCarbs.Add(unkeyedMeal);
        }
        if (bgCheck is not null) models.BGChecks.Add(bgCheck);
        if (note is not null) models.Notes.Add(note);
        if (calculation is not null) models.BolusCalculations.Add(calculation);
        if (deviceEvent is not null)
        {
            models.DeviceEvents.Add(deviceEvent);
            if (c.ParsedDeviceEventType is DeviceEventType.PumpSuspend or DeviceEventType.PumpResume)
                models.Suspensions.Add((batched, c.ParsedDeviceEventType));
        }
        if (tempBasal is not null) models.TempBasals.Add(tempBasal);
        if (activation is not null) models.Activations.Add((batched, activation));
        if (span is not null) models.Spans.Add((batched, span));
        if (bolus is not null && calculation is not null && id is not null) models.CalculationLinks.Add(id);
        if (!c.Writes<V4Models.CarbIntake>() && !treatment.UnreadDoses.HasFlag(UnreadDoses.Carbs) && !treatment.LeavesCarbs
            && !SwitchedOffRecords.Types.Contains(typeof(V4Models.CarbIntake)) && isStored
            && mealCarbs.GetValueOrDefault(id!) is { Record: { } absent } && absent.LegacyId != id)
        {
            // A held food log is served to no client, so a meal sent without it does not take it out.
            if (!string.IsNullOrEmpty(absent.LegacyId))
                models.AbsentMealCarbs[id!] = absent;
            else if (FoodLogCarbs.ServedToLoops(absent.SyncIdentifier))
                models.AbsentUnkeyedMealCarbs[id!] = absent;
        }
        models.Classified.Add(batched);

        // The Note has the text, and a span or the record of the event type itself has that type, where a dose beside
        // it says another. A follower that copies the records announces the one that holds the flag.
        void LeaveAnnouncementToOne()
        {
            if (treatment.IsAnnouncement != true)
                return;

            V4Models.IV4Record?[] records = [note, activation, deviceEvent, tempBasal, bgCheck, calculation, bolus, carbs];
            foreach (var other in records.OfType<V4Models.IV4Record>().Skip(span is null ? 1 : 0))
                UploadedRest.LeaveAnnouncementToAnother(other.AdditionalProperties);
        }
    }

    /// <summary>
    /// Writes the batch's profile activations through <see cref="ProfileActivationWriter.WriteBatchAsync"/>,
    /// withholding those whose legacy id the user deleted, which the store would refuse.
    /// </summary>
    private async Task WriteActivationsAsync(
        List<(BatchTreatment Treatment, V4Models.ProfileActivation Model)> activations, StoredRows stored,
        TreatmentDecomposition result, TakenOverRows takenOver, Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin,
        CancellationToken ct)
    {
        if (activations.Count == 0)
            return;

        var kinds = stored.Kinds();
        var unstored = activations
            .Select(a => a.Model.LegacyId)
            .OfType<string>()
            .Where(id => kinds.GetValueOrDefault(id)?.Contains(typeof(V4Models.ProfileActivation)) != true)
            .ToList();
        var deleted = unstored.Count == 0
            ? new HashSet<string>()
            : (await _repositories.ProfileActivations.GetHeldLegacyIdsAsync(unstored, ct)).Held;

        var writes = new List<ProfileActivationWrite>();
        foreach (var (_, model) in activations)
        {
            if (model.LegacyId is { } legacyId && deleted.Contains(legacyId))
            {
                result.SkippedDeleted++;
                continue;
            }

            var shown = StoredUnder(stored.Of<V4Models.ProfileActivation>(), model.LegacyId);
            // A stored activation the history clamp hides stays as stored: the writer cannot see which others it ends.
            if (shown is null && model.LegacyId is { } key && kinds.GetValueOrDefault(key)?.Contains(typeof(V4Models.ProfileActivation)) == true)
            {
                result.UnchangedRecords.Add(model);
                continue;
            }

            writes.Add(new ProfileActivationWrite(model, shown));
        }

        if (writes.Count == 0)
            return;

        await _patientDeviceStamper.StampAsync(
            [.. writes.Select(w => w.Activation)], V4Models.DeviceAttributionCategories.ProfileActivation, batchSource: null, ct);
        await _profileActivationWriter.WriteBatchAsync(writes, async settled =>
        {
            var written = await UpsertTableAsync(_repositories.ProfileActivations, [.. settled], result, takenOver, treatmentOf, origin, ct);
            var byId = written.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
            return [.. settled.Select(a => byId.GetValueOrDefault(a.Id))];
        }, ct);
    }

    /// <summary>
    /// Gives each temp basal the insulin of the activation running at its start, else the primary bolus
    /// insulin, then resolves the rates of those uploaded as a percent. Runs after the batch's
    /// activations are written, so a temp basal sees the switches before it in the batch.
    /// </summary>
    private async Task SettleTempBasalsAsync(List<V4Models.TempBasal> tempBasals, CancellationToken ct)
    {
        if (tempBasals.Count == 0)
            return;

        var contexts = await _activeProfileResolver.GetActiveInsulinContextsAsync(
            [.. tempBasals.Select(t => t.StartMills)], ct);
        V4Models.TreatmentInsulinContext? primary = null;
        var primaryRead = false;
        foreach (var (tempBasal, context) in tempBasals.Zip(contexts))
        {
            if (context is null && !primaryRead)
            {
                primary = await _insulinRepo.GetPrimaryBolusInsulinAsync(ct) is { } insulin
                    ? V4Models.TreatmentInsulinContext.From(insulin)
                    : null;
                primaryRead = true;
            }

            tempBasal.InsulinContext = context ?? primary;
        }

        await _relativeTempBasalRates.ResolveAsync(tempBasals, ct);
    }

    /// <summary>
    /// Links each bolus, and each profile activation's snapshot insulin, whose context names an insulin the
    /// person has to it, in one read of their insulins. One whose context names none the person has stays
    /// unlinked: the insulin is the person's to add, never made from a label. An activation runs before the
    /// temp basals that read its insulin, so it links before it is written.
    /// </summary>
    private async Task LinkInsulinsAsync(
        List<V4Models.Bolus> boluses, List<(BatchTreatment Treatment, V4Models.ProfileActivation Model)> activations,
        CancellationToken ct)
    {
        static bool Unlinked(V4Models.TreatmentInsulinContext? context) =>
            context is { PatientInsulinId: var id } && id == Guid.Empty;

        var unlinkedBoluses = boluses.Where(b => Unlinked(b.InsulinContext)).ToList();
        var unlinkedSnapshots = activations
            .Select(a => a.Model.Snapshot)
            .OfType<V4Models.ProfileActivationSnapshot>()
            .Where(s => Unlinked(s.Insulin))
            .ToList();
        if (unlinkedBoluses.Count == 0 && unlinkedSnapshots.Count == 0)
            return;

        var insulins = (await _insulinRepo.GetAllAsync(ct)).ToList();
        static V4Models.TreatmentInsulinContext Linked(
            V4Models.TreatmentInsulinContext context, List<V4Models.PatientInsulin> insulins, V4Models.InsulinRole role) =>
            V4Models.PatientInsulinLinker.Link(context, insulins, role) ?? context;

        foreach (var bolus in unlinkedBoluses)
            bolus.InsulinContext = Linked(bolus.InsulinContext!, insulins, V4Models.InsulinRole.Bolus);
        foreach (var snapshot in unlinkedSnapshots)
            snapshot.Insulin = Linked(snapshot.Insulin!, insulins, V4Models.InsulinRole.Basal);
    }

    /// <summary>Links each bolus to the calculation written beside it under its legacy id.</summary>
    private static void LinkCalculations(BatchModels models, IReadOnlyList<V4Models.BolusCalculation> written)
    {
        if (models.CalculationLinks.Count == 0)
            return;

        var calculations = written
            .Where(c => c.LegacyId is { } id && models.CalculationLinks.Contains(id))
            .GroupBy(c => c.LegacyId!)
            .ToDictionary(g => g.Key, g => g.Last().Id, StringComparer.Ordinal);
        foreach (var bolus in models.Boluses)
        {
            if (bolus.LegacyId is { } id && calculations.TryGetValue(id, out var calculationId))
                bolus.BolusCalculationId = calculationId;
        }
    }

    /// <summary>
    /// Keeps a legacy <see cref="Treatment.FoodType"/> as its carb intake's one <see cref="TreatmentFood"/>
    /// line, for the carb intakes the batch inserted that hold no line yet, in one read and one write.
    /// </summary>
    /// <remarks>
    /// These rows are also the user-editable food-breakdown surface (<see cref="ITreatmentFoodService"/>,
    /// <c>/carbs/{id}/foods</c>), so a carb intake that updated a stored row is left to
    /// <see cref="FollowFoodLabelsAsync"/>, or keeps its lines when only its sync key named the row
    /// (<see cref="SettleFoodLinesAsync"/>). The existence check keeps the write idempotent; no unique index
    /// can, since a carb intake legitimately holds many lines. A line the store refuses
    /// (<see cref="StoreRefusal"/>) rejects its treatment, as <see cref="UpsertTableAsync{TRecord}"/>
    /// does a record, and the batch's other lines are written.
    /// </remarks>
    private async Task WriteFoodLinesAsync(
        BulkWrite<V4Models.CarbIntake> carbs, IReadOnlyDictionary<Guid, Treatment> foodLines,
        TreatmentDecomposition result, Func<V4Models.IV4Record, int?> treatmentOf, CancellationToken ct)
    {
        var created = carbs.Created
            .Select(c => (Carbs: c, Treatment: c.CorrelationId is { } group ? foodLines.GetValueOrDefault(group) : null))
            .Where(c => c.Treatment is { Carbs: > 0 and <= ValueLimits.Grams, FoodType: { } food } && !string.IsNullOrWhiteSpace(food))
            .Where(c => !OfRejected(c.Carbs, treatmentOf, result))
            .ToList();
        if (created.Count == 0)
            return;

        var lined = (await _treatmentFoodService.GetByCarbIntakeIdsAsync([.. created.Select(c => c.Carbs.Id)], ct))
            .Select(l => l.CarbIntakeId)
            .ToHashSet();
        List<TreatmentFood> lines =
            [.. created.Where(c => !lined.Contains(c.Carbs.Id)).Select(c => UploadedFoodLabel.LineOf(c.Carbs, c.Treatment!.FoodType!))];
        if (lines.Count == 0)
            return;

        await StoreRefusal.WriteEachRefusedAloneAsync(
            lines, batch => _treatmentFoodService.AddManyAsync(batch, ct), Reject);
        foreach (var (intake, _) in created.Where(c => !lined.Contains(c.Carbs.Id)))
            UploadedFoodLabel.Settle(intake);

        void Reject(TreatmentFood line, Exception refusal)
        {
            if (treatmentOf(created.First(c => c.Carbs.Id == line.CarbIntakeId).Carbs) is { } index)
                result.Reject(index, refusal);
        }
    }

    /// <summary>
    /// Settles, before they are written, what an edit of each stored carb intake does to the one line its upload made:
    /// while that line is as it was made it follows the label and grams, and goes when the label goes. A label sent
    /// first by an edit makes a line. Lines a person added, changed or removed stay that way.
    /// </summary>
    /// <remarks>
    /// The label a line was made from is kept on the carb intake (<see cref="UploadedFoodLabel"/>), which tells a line a
    /// person removed from one never made. A carb intake stored before it was kept has none, so there a removed line is
    /// made again by the next edit that sends a label.
    /// </remarks>
    /// <returns>The records whose stored row's lines change, with the label of the line to have in place, or null for none.</returns>
    private async Task<List<FollowedLabel>> FollowFoodLabelsAsync(BatchModels models, StoredRows stored, CancellationToken ct)
    {
        var followed = new List<FollowedLabel>();
        var edits = new List<(V4Models.CarbIntake Carbs, string? Label, V4Models.CarbIntake Stored)>();
        foreach (var carbs in models.CarbIntakes)
        {
            var sent = carbs.CorrelationId is { } group ? models.FoodLines.GetValueOrDefault(group) : null;
            var label = sent is { Carbs: > 0 and <= ValueLimits.Grams } ? UploadedFoodLabel.Read(sent.FoodType) : null;
            if (StoredUnder(stored.Of<V4Models.CarbIntake>(), carbs.LegacyId) is { } row)
                edits.Add((carbs, label, row));
            else
            {
                UploadedFoodLabel.Keep(carbs, label);
                KeepPending(carbs, label, replaced: null);
            }
        }

        if (edits.Count == 0)
            return followed;

        var lines = (await _treatmentFoodService.GetByCarbIntakeIdsAsync([.. edits.Select(e => e.Stored.Id)], ct))
            .ToLookup(l => l.CarbIntakeId);
        foreach (var (carbs, label, row) in edits)
        {
            var made = UploadedFoodLabel.Of(row);
            TreatmentFood[] held = [.. lines[row.Id]];
            // The history clamp may hide the lines, so none read is not none held.
            var follows = held.Length == 0
                ? (made is null || UploadedFoodLabel.IsPending(row)) && label is not null && !stored.Clamped
                : held is [var only] && UploadedFoodLabel.IsTheUploads(only, row);
            // A label whose line was never written, and that the app dropped since, leaves nothing to tell lines by.
            var isDropped = held.Length == 0 && label is null && UploadedFoodLabel.IsPending(row);
            UploadedFoodLabel.Keep(carbs, follows || isDropped ? label : made);
            if (follows && (held is not [var line] || line.Note != label || line.Carbs != carbs.Carbs.ToDecimal()))
            {
                followed.Add(new(carbs, row.Id, label));
                if (held.SingleOrDefault()?.Note is var replaced && replaced != label)
                    KeepPending(carbs, label, replaced);
            }
        }

        return followed;

        // The clamp can hide the row from the write that settles it.
        void KeepPending(V4Models.CarbIntake carbs, string? label, string? replaced)
        {
            if (label is not null && !stored.Clamped)
                UploadedFoodLabel.KeepPending(carbs, replaced);
        }
    }

    private sealed record FollowedLabel(V4Models.CarbIntake Written, Guid RowId, string? Label);

    /// <summary>Gives the row of each of <paramref name="followed"/> that was written its line, in place of the one it has.</summary>
    private async Task ReplaceFoodLinesAsync(
        IReadOnlyList<FollowedLabel> followed, BulkWrite<V4Models.CarbIntake> written,
        TreatmentDecomposition result, Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin, CancellationToken ct)
    {
        var rows = written.Concat(written.Unchanged).DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        var replaced = followed.Where(f => rows.ContainsKey(f.RowId) && !OfRejected(f.Written, treatmentOf, result)).ToList();
        if (replaced.Count == 0)
            return;

        await StoreRefusal.WriteEachRefusedAloneAsync(
            replaced,
            batch => _treatmentFoodService.ReplaceForCarbIntakesAsync(
                [.. batch.Select(f => f.RowId)],
                [.. batch.Where(f => f.Label is not null).Select(f => UploadedFoodLabel.LineOf(rows[f.RowId], f.Label!))],
                ct),
            (label, refusal) =>
            {
                if (treatmentOf(label.Written) is { } index)
                    result.Reject(index, refusal);
            });
        foreach (var label in replaced)
            UploadedFoodLabel.Settle(rows[label.RowId]);
        await AnnounceFoodAloneAsync(
            [.. written.Unchanged.IntersectBy(replaced.Where(f => !OfRejected(f.Written, treatmentOf, result)).Select(f => f.RowId), c => c.Id)],
            result, origin);
    }

    /// <summary>
    /// Settles the carbs of <paramref name="written"/> that got no line and wait for none: those written onto a row stored
    /// under another legacy id, whose lines stay as they are.
    /// </summary>
    private async Task SettleFoodLinesAsync(
        BulkWrite<V4Models.CarbIntake> written, TreatmentDecomposition result, Func<V4Models.IV4Record, int?> treatmentOf, CancellationToken ct)
    {
        var waiting = written.Concat(written.Unchanged)
            .Where(c => UploadedFoodLabel.IsPending(c) && !OfRejected(c, treatmentOf, result)).ToList();
        if (waiting.Count == 0)
            return;

        await using var db = await _contexts.CreateAsync(ct);
        await TreatmentFoodRepository.SettleUploadedAsync(db, [.. waiting.Select(c => c.Id).Distinct()], ct);
        waiting.ForEach(UploadedFoodLabel.Settle);
    }

    /// <summary>
    /// Reports <paramref name="carbs"/>, stored as they were sent and given another food, as updated: their food is part of
    /// the treatment they are served as.
    /// </summary>
    private async Task AnnounceFoodAloneAsync(
        IReadOnlyList<V4Models.CarbIntake> carbs, TreatmentDecomposition result, WriteOrigin origin)
    {
        if (carbs.Count == 0)
            return;

        result.UnchangedRecords.RemoveAll(carbs.Contains);
        result.UpdatedRecords.AddRange(carbs);
        if (_changes is not null)
            await _changes.PublishAsync(
                new RecordsChanged([new RecordTypeChange(typeof(V4Models.CarbIntake), origin, Created: [], carbs, Deleted: []) { Vacated = carbs }]),
                CancellationToken.None);
    }

    /// <summary>
    /// One table's bulk upsert, retried as <see cref="StoreRefusal.WriteEachRefusedAloneAsync{T, TResult}"/>
    /// says; each record refused rejects its treatment, and the records of other tables already written for
    /// it stay written.
    /// Nothing more of a rejected treatment is written: the records of one rejected by an earlier write
    /// are dropped (<see cref="OfRejected"/>).
    /// </summary>
    private static async Task<BulkWrite<TRecord>> UpsertTableAsync<TRecord>(
        IBulkUpsertRepository<TRecord> repository, List<TRecord> records, TreatmentDecomposition result,
        TakenOverRows takenOver, Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record
    {
        records = [.. records.Where(r => !OfRejected(r, treatmentOf, result))];
        var writes = await StoreRefusal.WriteEachRefusedAloneAsync(
            records, batch => BulkUpsertAsync(repository, [.. batch], result, origin, ct, takenOver.By<TRecord>([.. batch])), Reject);
        var written = writes is [var only]
            ? only
            : new BulkWrite<TRecord>([.. writes.SelectMany(w => w)], 0)
            {
                Updated = [.. writes.SelectMany(w => w.Updated)],
                Unchanged = [.. writes.SelectMany(w => w.Unchanged)],
            };
        // Another write under way stored this part first, and announced the treatment with it.
        foreach (var record in written.Updated.Concat(written.Unchanged))
        {
            if (treatmentOf(record) is { } index)
                UploadedAnnouncements.Current?.Settle(index);
        }

        return written;

        void Reject(TRecord record, Exception refusal)
        {
            if (treatmentOf(record) is { } index)
                result.Reject(index, refusal);
        }
    }

    /// <summary>
    /// Hold edits to a served food log via <see cref="FoodLogCarbHolds"/>. Legacy writes
    /// retain the connector key and any omitted fat or protein values. A write by the id a held food log was served
    /// under edits the held one, or stores nothing when a person deleted that: stored as carbs of its own, the meal
    /// would count twice.
    /// </summary>
    private async Task HoldEditedFoodLogsAsync(
        BatchModels models, IEnumerable<V4Models.CarbIntake> storedRows, TreatmentDecomposition result,
        Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin, CancellationToken ct)
    {
        var carbs = models.CarbIntakes;
        var accepted = carbs.Where(record => !OfRejected(record, treatmentOf, result))
            .Select(record => (Record: record, Stored: StoredUnder(storedRows, record.LegacyId)))
            .ToList();
        var unstored = accepted.Where(a => a.Stored is null).Select(a => a.Record.LegacyId).OfType<string>()
            .Where(ReplacedFoodLog.MayBeNamedBy).ToList();
        var replaced = unstored.Count == 0
            ? new Dictionary<string, ReplacedFoodLog>()
            : await _repositories.CarbIntakes.GetReplacedFoodLogsAsync(unstored, ct);

        foreach (var (record, stored) in accepted)
        {
            if (stored is not null)
            {
                if (!await HoldEditedFoodLogAsync(stored, record, result, treatmentOf, origin, ct))
                    continue;
                carbs.Remove(record);
                Hold(record, stored.Id);
            }
            else if (record.LegacyId is { } id && replaced.TryGetValue(id, out var log))
            {
                carbs.Remove(record);
                if (log.Held is { } held)
                    await EditHeldFoodLogAsync(held, record, result, origin, ct);
                Hold(record, null);
            }
        }

        // The text of a meal goes with it, or clients would be served a note in its place.
        void Hold(V4Models.CarbIntake record, Guid? servedId)
        {
            if (treatmentOf(record) is not { } index || result.Rejected.ContainsKey(index))
                return;
            var at = models.Classified.FindIndex(t => t.Index == index);
            if (at < 0 || !models.Classified[at].Classification.Tables
                    .All(table => table == typeof(V4Models.CarbIntake) || table == typeof(V4Models.Note)))
                return;

            models.Notes.RemoveAll(note => treatmentOf(note) == index);
            // A note an earlier write stored is dropped with the other parts the treatment does not write.
            models.Classified[at] = models.Classified[at] with
            {
                Classification = models.Classified[at].Classification with { Tables = new HashSet<Type> { typeof(V4Models.CarbIntake) } },
            };
            result.Hold(index, servedId);
        }
    }

    private async Task EditHeldFoodLogAsync(
        V4Models.CarbIntake held, V4Models.CarbIntake record, TreatmentDecomposition result, WriteOrigin origin, CancellationToken ct)
    {
        await KeepOmittedNutritionAsync(held, record, ct);
        if (!FoodLogCarbHolds.EditsTheEntry(held, record))
            return;

        (held.Timestamp, held.UtcOffset, held.Carbs) = (record.Timestamp, record.UtcOffset, record.Carbs);
        (held.CarbTime, held.AbsorptionTime, held.FatGrams, held.ProteinGrams) =
            (record.CarbTime, record.AbsorptionTime, record.FatGrams, record.ProteinGrams);
        try
        {
            result.UpdatedRecords.Add(await _repositories.CarbIntakes.UpdateAsync(held.Id, held, origin, ct));
        }
        catch (KeyNotFoundException)
        {
            // A person deleted it since it was read.
        }
    }

    /// <summary>
    /// Whether <paramref name="record"/>, sent for <paramref name="served"/>, was an edit of a served food log and is
    /// stored as its held copy, or rejected when another write overtook it. Otherwise it is still to be written, with
    /// what it omitted of a served food log.
    /// </summary>
    private async Task<bool> HoldEditedFoodLogAsync(
        V4Models.CarbIntake served, V4Models.CarbIntake record, TreatmentDecomposition result,
        Func<V4Models.IV4Record, int?> treatmentOf, WriteOrigin origin, CancellationToken ct)
    {
        if (!FoodLogCarbHolds.IsServed(served))
            return false;

        record.SyncIdentifier = served.SyncIdentifier;
        await KeepOmittedNutritionAsync(served, record, ct);
        if (!FoodLogCarbHolds.EditsTheEntry(served, record))
            return false;

        if (await _foodLogHolds.HoldAsync(served, record, origin, ct) is { } held)
            result.UpdatedRecords.Add(held);
        else if (treatmentOf(record) is { } index)
            result.Reject(index, RecreationBlockedException.ForSyncKey(nameof(V4Models.CarbIntake), served.DataSource!, served.SyncIdentifier!));
        return true;
    }

    /// <summary>Gives <paramref name="record"/> the fat and protein of the food log <paramref name="served"/> that its client left out or sent back rounded.</summary>
    private async Task KeepOmittedNutritionAsync(V4Models.CarbIntake served, V4Models.CarbIntake record, CancellationToken ct)
    {
        static bool Echoes(double? incoming, double? projected) =>
            projected is { } grams && (incoming == grams || incoming == Math.Round(grams));

        record.FatGrams ??= served.FatGrams;
        record.ProteinGrams ??= served.ProteinGrams;
        if (record.FatGrams != served.FatGrams || record.ProteinGrams != served.ProteinGrams)
        {
            // Legacy JSON rounds grams after applying any portion totals.
            var lines = new CarbFoodIndex(await _treatmentFoodService.GetByCarbIntakeIdsAsync([served.Id], ct)).For(served.Id);
            if (Echoes(record.FatGrams, LegacyTreatmentTables.DeriveTotalFat(lines) ?? served.FatGrams))
                record.FatGrams = served.FatGrams;
            if (Echoes(record.ProteinGrams, LegacyTreatmentTables.DeriveTotalProtein(lines) ?? served.ProteinGrams))
                record.ProteinGrams = served.ProteinGrams;
        }
    }

    /// <summary>Whether <paramref name="record"/> belongs to a treatment the batch has rejected.</summary>
    private static bool OfRejected(
        V4Models.IV4Record record, Func<V4Models.IV4Record, int?> treatmentOf, TreatmentDecomposition result) =>
        treatmentOf(record) is { } index && result.Rejected.ContainsKey(index);

    #endregion

    /// <inheritdoc />
    /// <remarks>
    /// The tables are swept in one transaction, as <see cref="DeleteFromSourceAsync"/>'s are: the
    /// delete takes every copy in each row's duplicate group (<see cref="DuplicateDelete.EveryCopy"/>),
    /// except where a person's delete of a device change keeps an inferred copy
    /// (<c>DeviceEventRepository.PersonsDeletesOfAsync</c>), and a failure on a later table must
    /// not leave the treatment half deleted.
    /// </remarks>
    public Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default) =>
        DeleteByLegacyIdsAsync([legacyId], origin, ct, keptCarbs: [.. HiddenMealCarbsScope.Of(legacyId).Select(c => c.Id)]);

    /// <param name="legacyIds">The legacy ids whose rows are deleted.</param>
    /// <param name="origin">Write classification of the delete.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="duplicates">How the copies deduplication linked the rows to are handled.</param>
    /// <param name="carbIntakes">Carb intakes deleted with them, by row id.</param>
    /// <param name="withSpans">Whether their override and temporary target spans are deleted with them.</param>
    /// <param name="rows">Other records deleted with them, by row alone.</param>
    /// <param name="keptCarbs">Carb intakes that stay, by row id, with their copies.</param>
    private async Task<int> DeleteByLegacyIdsAsync(
        string[] legacyIds, WriteOrigin origin, CancellationToken ct,
        DuplicateDelete duplicates = DuplicateDelete.EveryCopy, Guid[]? carbIntakes = null, bool withSpans = false,
        IReadOnlyCollection<StoredTreatmentRow>? rows = null, IReadOnlyList<Guid>? keptCarbs = null)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await DeleteDecomposedAsync(
            db,
            new DecomposedDelete(
                legacyIds, Source: null, $"legacy_id={string.Join(",", legacyIds)}", duplicates,
                Spans: withSpans ? StoredTreatmentSpans(db, legacyIds) : null,
                CarbIntakes: carbIntakes,
                ServedNotes: null)
            { Rows = rows ?? [], KeptCarbs = keptCarbs ?? [] },
            origin,
            ct);
    }

    /// <inheritdoc />
    public async Task<int> DeleteNotesServedWithSpansAsync(
        IReadOnlyCollection<StateSpan> spans, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var removed = new Removals();
        foreach (var bySource in spans.Where(s => s.OriginalId is not null).GroupBy(s => s.Source))
        {
            var forms = LegacyIdCase.LookupForms([.. bySource.Select(s => s.OriginalId!)]);
            var served = db.StateSpans.IncludingDeleted().Where(s => s.Source == bySource.Key && forms.Contains(s.LegacyId!));
            // Stryker disable once String,NullCoalescing : the audit scope is free text that only the Postgres audit trail records, which no unit test reads
            var scope = $"notes_served_with_spans,data_source={bySource.Key ?? "null"}";
            removed.Add(typeof(V4Models.Note), await db.AuditedSoftDeleteWithIdsAsync(
                LegacyTreatmentTables.NotesDeletedWithSpans(db, bySource.Key, served),
                _auditContext, scope, DuplicateDelete.EveryCopy, ct));
        }

        await AnnounceRemovedAsync(removed, WriteOrigin.Live, ct);
        return removed.Count;
    }

    /// <inheritdoc />
    public async Task<int> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        if (legacyIds.Count == 0)
            return 0;

        var ids = legacyIds.ToArray();
        var forms = LegacyIdCase.LookupForms(ids);
        var spans = LegacyTreatmentTables.ServedStateSpansFromSource(db, source)
            .Where(s => forms.Contains(s.LegacyId!));
        return await DeleteDecomposedAsync(
            db,
            new DecomposedDelete(
                ids, source, $"data_source={source};legacy_id={string.Join(",", ids)}", DuplicateDelete.PromoteSurvivor,
                Spans: spans,
                CarbIntakes: null,
                ServedNotes: LegacyTreatmentTables.NotesServedWithSpans(db, source, spans)),
            WriteOrigin.Live,
            ct);
    }

    /// <summary>
    /// What a delete of decomposed rows takes: the decomposed tables' rows under the legacy ids, of
    /// one data source or of every source (<c>Source</c> null), with the state spans and carb intakes
    /// (by row id) deleted beside them. <c>ServedNotes</c> are notes served as part of another record:
    /// they are counted off the total, so the delete reports the treatments it took rather than the rows.
    /// </summary>
    private sealed record DecomposedDelete(
        string[] LegacyIds, string? Source, string Scope, DuplicateDelete Duplicates,
        IQueryable<StateSpanEntity>? Spans, Guid[]? CarbIntakes, IQueryable<NoteEntity>? ServedNotes)
    {
        /// <summary>Records deleted beside them by row id alone, whatever legacy id they are under.</summary>
        public IReadOnlyCollection<StoredTreatmentRow> Rows { get; init; } = [];

        /// <summary>The carb intakes under the legacy ids that stay, by row id.</summary>
        public IReadOnlyList<Guid> KeptCarbs { get; init; } = [];

        /// <summary>
        /// Whether the rows are second copies, which the record they were joined with stands for: it took the category a
        /// person gave the copy.
        /// </summary>
        public bool JoinsCopies { get; init; }
    }

    /// <summary>What a delete made around the repositories took, table by table.</summary>
    private sealed class Removals
    {
        private readonly List<(Type Model, AuditedSoftDeleteResult<Guid> Rows)> _deletes = [];

        /// <summary>The tables to announce as written; those that lost rows are among them.</summary>
        public HashSet<Type> Written { get; } = [];

        /// <summary>The profile activations whose neighbours are settled again; those deleted are among them.</summary>
        public HashSet<Guid> Activations { get; } = [];

        /// <summary>What the pump suspensions have to follow.</summary>
        public RemovedPumpEvents.Removed PumpEvents { get; set; } = RemovedPumpEvents.Removed.None;

        /// <summary>How many rows went.</summary>
        public int Count => _deletes.Sum(d => d.Rows.Count);

        /// <returns>How many rows <paramref name="rows"/> took.</returns>
        public int Add(Type model, AuditedSoftDeleteResult<Guid> rows)
        {
            _deletes.Add((model, rows));
            if (rows.Count > 0)
                Written.Add(model);
            if (model == typeof(V4Models.ProfileActivation))
                Activations.UnionWith(rows.Entities);
            return rows.Count;
        }

        /// <summary>How many rows of <paramref name="model"/> went, those no delete named among them.</summary>
        public int CountOf(Type model) => _deletes.Where(d => d.Model == model).Sum(d => d.Rows.Count);

        public IReadOnlyList<Guid> DeletedOf(Type model) => Of(model, rows => rows.Entities);

        public IReadOnlyList<Guid> CopiesOf(Type model) => Of(model, rows => rows.Copies);

        public IReadOnlyList<Guid> PromotedOf(Type model) => Of(model, rows => rows.Promoted);

        /// <summary>The state spans opened again, by row id.</summary>
        public IReadOnlyList<Guid> ReopenedSpans => Of(typeof(StateSpan), rows => rows.Reopened);

        /// <summary>The live rows whose group reads show otherwise since: promoted, or served under another id.</summary>
        public IReadOnlyList<Guid> ShownOf(Type model) =>
            [.. PromotedOf(model).Union(Of(model, rows => rows.Reidentified)).Except(DeletedOf(model))];

        private List<Guid> Of(Type model, Func<AuditedSoftDeleteResult<Guid>, IEnumerable<Guid>> ids) =>
            [.. _deletes.Where(d => d.Model == model).SelectMany(d => ids(d.Rows)).Distinct()];
    }

    /// <summary>
    /// Sweeps the decomposed tables in one transaction, since a failure on a later table must not leave
    /// the treatment half deleted, and settles after its commit. These deletes bypass the repository
    /// chokepoint; <see cref="SettleAfterDeleteAsync"/> announces them and runs the device-event reaction.
    /// </summary>
    private async Task<int> DeleteDecomposedAsync(
        NocturneDbContext db, DecomposedDelete delete, WriteOrigin origin, CancellationToken ct)
    {
        var (deleted, removed) = await db.ExecuteInTransactionAsync(
            token => SweepDecomposedTablesAsync(db, delete, token), ct: ct);

        if (deleted > 0)
            Logger.LogDebug(
                "Soft-deleted {Count} v4 records for {Treatments} legacy treatment(s)", deleted, delete.LegacyIds.Length);

        await SettleAfterDeleteAsync(removed, AnnounceRemovedAsync, origin, ct);
        return deleted;
    }

    /// <summary>
    /// Those of <paramref name="spans"/>, which are locked, that a person moved to another category, where a source takes
    /// its record back: it does not take back what the person made of it. None for an app, which takes back its own.
    /// </summary>
    private static async Task<Guid[]> MovedFromASourceAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> spans, bool ofASource, CancellationToken ct) =>
        ofASource || NightscoutPull.IsUnderWay
            ? await DecomposedTreatmentTables.SpansMovedByAPersonAsync(db, spans, ct)
            : [];

    private async Task<(int Count, Removals Removed)> SweepDecomposedTablesAsync(
        NocturneDbContext db, DecomposedDelete delete, CancellationToken ct)
    {
        var servedNotes = delete.ServedNotes is null ? 0 : await delete.ServedNotes.CountAsync(ct);
        var removed = new Removals();
        foreach (var table in DecomposedTreatmentTables.All.Where(table => !SwitchedOffRecords.Types.Contains(table.Model)))
        {
            removed.Add(table.Model, await table.SoftDeleteAsync(
                db, delete.LegacyIds, delete.Source, _auditContext, delete.Scope, delete.Duplicates,
                kept: table.Model == typeof(V4Models.CarbIntake) ? delete.KeptCarbs : [], ct));
        }

        if (delete.CarbIntakes is { Length: > 0 } carbIntakes && !SwitchedOffRecords.Types.Contains(typeof(V4Models.CarbIntake)))
        {
            removed.Add(typeof(V4Models.CarbIntake), await db.AuditedSoftDeleteWithIdsAsync(
                db.CarbIntakes.Where(c => carbIntakes.Contains(c.Id)), _auditContext, delete.Scope, delete.Duplicates, ct));
        }

        if (delete.Spans is not null)
        {
            await DecomposedTreatmentTables.LockSpansAsync(db, delete.LegacyIds, ct);
            var moved = delete.JoinsCopies ? [] : await MovedFromASourceAsync(db, delete.Spans, delete.Source is not null, ct);
            removed.Add(typeof(StateSpan), await db.AuditedSoftDeleteWithIdsAsync(
                delete.Spans.Where(s => !moved.Contains(s.Id)), _auditContext, delete.Scope, delete.Duplicates, ct));
        }

        foreach (var rows in delete.Rows.Where(row => !SwitchedOffRecords.Types.Contains(row.Model)).GroupBy(row => row.Model, row => row.Id))
        {
            Guid[] ids = [.. rows];
            removed.Add(rows.Key, rows.Key == typeof(StateSpan)
                ? await db.AuditedSoftDeleteWithIdsAsync(
                    TreatmentSpans(db).Where(s => ids.Contains(s.Id)), _auditContext, delete.Scope, delete.Duplicates, ct)
                : await DecomposedTreatmentTables.All.Single(table => table.Model == rows.Key)
                    .SoftDeleteRowsAsync(db, ids, _auditContext, delete.Scope, delete.Duplicates, ct));
        }

        await DeleteSuspensionsOfAsync(
            db, removed,
            new(delete.LegacyIds, [.. delete.Rows.Where(row => row.Model == typeof(V4Models.DeviceEvent)).Select(row => row.Id)]),
            delete.Scope, delete.Duplicates, ct);
        return (removed.Count - servedNotes, removed);
    }

    /// <summary>
    /// Deletes the pump suspensions the suspends among <paramref name="removed"/> opened. They are not counted: a
    /// suspension is part of the suspend that opened it.
    /// </summary>
    private async Task DeleteSuspensionsOfAsync(
        NocturneDbContext db, Removals removed, (string[] LegacyIds, Guid[] RowIds) asked, string scope, DuplicateDelete duplicates,
        CancellationToken ct)
    {
        removed.PumpEvents = await RemovedPumpEvents.DeleteSuspensionsAsync(
            db, await DeletedDeviceEventsAsync(db, removed, asked, ct), scope, duplicates, ct);
    }

    /// <summary>
    /// The device events a delete of the legacy ids and rows <paramref name="asked"/> took. Over
    /// <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/> it names none, so the deleted ones it asked
    /// for and their copies are read.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> DeletedDeviceEventsAsync(
        NocturneDbContext db, Removals removed, (string[] LegacyIds, Guid[] RowIds) asked, CancellationToken ct)
    {
        var named = removed.DeletedOf(typeof(V4Models.DeviceEvent));
        if (named.Count == removed.CountOf(typeof(V4Models.DeviceEvent)))
            return named;

        var forms = LegacyIdCase.LookupForms(asked.LegacyIds);
        await db.PlanForEachArrayAsync(Math.Max(forms.Length, asked.RowIds.Length), ct);
        Guid[] ids = [.. await db.DeviceEvents.IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null && ((e.LegacyId != null && forms.Contains(e.LegacyId)) || asked.RowIds.Contains(e.Id))).Select(e => e.Id).ToListAsync(ct)];
        return await _repositories.DeviceEvents.WithCopiesAsync(ids, ct);
    }

    /// <summary>Settles the suspensions around those a delete took, then announces the ones it took and those it opened again.</summary>
    /// <remarks>
    /// Whether or not the request is cancelled, and a failure is logged rather than thrown: the delete stands, the same
    /// one sent again finds no event, and what else follows the delete must still run.
    /// </remarks>
    private async Task SettlePumpEventsAsync(RemovedPumpEvents.Removed removed, WriteOrigin origin)
    {
        try
        {
            if (removed.Resumes.Count > 0 || removed.Keys.Count > 0)
                await SettleAsNoOneAsync(async settling =>
                {
                    if (settling != this)
                    {
                        await using var db = await settling._contexts.CreateAsync(CancellationToken.None);
                        removed = await db.ExecuteInTransactionAsync(
                            token => RemovedPumpEvents.WithHiddenAsync(db, removed, "pump_events_deleted", token), ct: CancellationToken.None);
                    }

                    await settling.SettleRemovedAsync(removed, origin);
                });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not settled after a delete of pump events");
        }

        await AnnounceSuspensionsAsync(removed, origin);
    }

    private Task SettleRemovedAsync(RemovedPumpEvents.Removed removed, WriteOrigin origin) =>
        _removedPumpEvents.SettleAsync(removed, ids => FoldPumpEventsAsync(ids, origin), origin, CancellationToken.None);

    /// <summary>
    /// Runs <paramref name="settle"/> with this decomposer or, of a history-clamped writer, with one in a scope that reads as
    /// no one, as <see cref="DropAbsentAsync"/> settles: which suspensions a record gave their start or end does not depend
    /// on who took the record away. A span it brings into the window is marked (<see cref="ClampedWriteScope"/>).
    /// </summary>
    private Task<T> SettleAsNoOneAsync<T>(Func<TreatmentDecomposer, Task<T>> settle) => RowsAsRead.ApartAsync(async () =>
    {
        await using (var db = await _contexts.CreateAsync(CancellationToken.None))
        {
            if (!db.HistoryClamped)
                return await settle(this);
        }

        await using var job = TenantJobScope.Open(
            _services, _services.GetRequiredService<ITenantAccessor>().Context, SuspensionsSettledActor);
        using var clampedWrite = ClampedWriteScope.Open();
        return await settle(ActivatorUtilities.CreateInstance<TreatmentDecomposer>(job.ServiceProvider));
    });

    /// <inheritdoc cref="SettleAsNoOneAsync{T}"/>
    private Task SettleAsNoOneAsync(Func<TreatmentDecomposer, Task> settle) =>
        SettleAsNoOneAsync(async settling =>
        {
            await settle(settling);
            return true;
        });

    /// <summary>Announces the suspensions <paramref name="removed"/> names, and those their delete opened again.</summary>
    private async Task AnnounceSuspensionsAsync(RemovedPumpEvents.Removed removed, WriteOrigin origin)
    {
        if (removed.Suspensions.Count > 0 && _changes is not null)
            await _changes.PublishAsync(
                new RecordsChanged([new RecordTypeChange(typeof(StateSpan), origin, Created: [], [], removed.Suspensions)]),
                CancellationToken.None);
        if (origin == WriteOrigin.Live)
            await AnnounceReopenedAsync(removed.Reopened);
    }

    /// <inheritdoc />
    public Task SettleDeletedPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds) =>
        SettleDeletedPumpEventsAsync(async (db, token) => await RemovedPumpEvents.DeleteSuspensionsAsync(
            db, await _repositories.DeviceEvents.WithCopiesAsync(deviceEventIds, token), "pump_events_deleted",
            DuplicateDelete.EveryCopy, token));

    /// <inheritdoc />
    public async Task SettleGonePumpStatusesAsync(IReadOnlyCollection<V4Models.PumpSnapshot> statuses, WriteOrigin origin)
    {
        if (statuses.Count == 0)
            return;

        try
        {
            var removed = await SettleAsNoOneAsync(async settling =>
            {
                await using var db = await settling._contexts.CreateAsync(CancellationToken.None);
                return await db.ExecuteInTransactionAsync(
                    token => RemovedPumpEvents.DeleteStatusSuspensionsAsync(db, statuses, "pump_statuses_gone", token), ct: CancellationToken.None);
            });
            try
            {
                await SettleAsNoOneAsync(async settling =>
                {
                    foreach (var status in statuses)
                    {
                        var key = PumpSuspensionSpanKeys.OfStatus(status.Id);
                        await settling._removedPumpEvents.SettleStatusAsync(
                            status, removed with { Suspensions = [.. removed.Suspensions.Where(s => s.OriginalId == key)] },
                            ids => settling.FoldPumpEventsAsync(ids, origin), origin, CancellationToken.None);
                    }
                });
            }
            finally
            {
                await AnnounceSuspensionsAsync(removed, origin);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not settled after a delete of a device status");
        }
    }

    /// <inheritdoc />
    public async Task<int> RemovePumpSuspensionsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        var count = 0;
        foreach (var key in keys)
        {
            await using var db = await _contexts.CreateAsync(ct);
            var removed = await db.ExecuteInTransactionAsync(
                token => RemovedPumpEvents.DeleteUneditedAsync(db, [key], "pump_suspensions_without_a_record", token), ct: ct);
            try
            {
                await SettleRemovedAsync(removed, WriteOrigin.Backfill);
            }
            catch
            {
                // Once it is gone, a run again would not find the time to work out.
                await _stateSpanService.BulkRestoreStateSpansAsync(
                    [.. removed.Suspensions.Select(s => s.RecordId).OfType<Guid>()], WriteOrigin.Backfill, CancellationToken.None);
                throw;
            }

            await AnnounceSuspensionsAsync(removed, WriteOrigin.Backfill);
            count += removed.Suspensions.Count;
        }

        return count;
    }

    /// <inheritdoc />
    public async Task<T> EditPumpEventsAsync<T>(
        IReadOnlyCollection<(V4Models.DeviceEvent Stored, V4Models.DeviceEvent Sent)> edits, Func<Task<T>> write)
    {
        var read = edits.Where(e => V4Models.PumpSuspensionEvents.Reads(e.Stored) || V4Models.PumpSuspensionEvents.Types.Contains(e.Sent.EventType))
            .Where(e => e.Stored.EventType != e.Sent.EventType
                || RecordTime.AtMillisecond(e.Stored.Timestamp) != RecordTime.AtMillisecond(e.Sent.Timestamp))
            .Select(e => e.Stored).ToList();
        if (read.Count == 0)
            return await write();

        List<V4Models.DeviceEvent> held = [.. read.Where(V4Models.PumpSuspensionEvents.Reads)];
        var written = await FollowingPumpEventsAsync(held, write, WriteOrigin.Live);
        await FoldUncoveredAsync(await FollowPumpEventsAsync(held, now: null, WriteOrigin.Live), WriteOrigin.Live);
        try
        {
            await SettleAsNoOneAsync(settling => settling.FoldPumpEventsAsync([.. read.Select(e => e.Id)], WriteOrigin.Live));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Edited pump events were not folded again");
        }

        return written;
    }

    /// <summary>What <see cref="RemovedPumpEvents.MoveAsync"/> does, for a writer of any history.</summary>
    private Task<IReadOnlyList<RemovedPumpEvents.Uncovered>> MovePumpEventsAsync(
        IReadOnlyList<RemovedPumpEvents.Moved> moved, WriteOrigin origin, CancellationToken ct) =>
        moved.Count == 0
            ? Task.FromResult<IReadOnlyList<RemovedPumpEvents.Uncovered>>([])
            : SettleAsNoOneAsync(settling => settling._removedPumpEvents.MoveAsync(moved, origin, ct));

    /// <summary>Takes back what <paramref name="events"/>, stored suspends and resumes that are of another type now, did.</summary>
    /// <remarks>A failure is logged rather than thrown, as in <see cref="SettlePumpEventsAsync"/>: the events are written.</remarks>
    private async Task TakeBackRetypedPumpEventsAsync(IReadOnlyCollection<V4Models.DeviceEvent> events, WriteOrigin origin)
    {
        List<V4Models.DeviceEvent> read = [.. events.Where(V4Models.PumpSuspensionEvents.Reads)];
        if (read.Count == 0)
            return;

        try
        {
            await using var db = await _contexts.CreateAsync(CancellationToken.None);
            var removed = await RowsAsRead.ApartAsync(() => db.ExecuteInTransactionAsync(
                token => RemovedPumpEvents.TakeBackAsync(db, read, "pump_events_retyped", token), ct: CancellationToken.None));
            await SettlePumpEventsAsync(removed, origin);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not settled after an edit of the type of pump events");
        }
    }

    /// <inheritdoc />
    public Task SettleWithdrawnPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds, DateTime? auditedSince) =>
        SettleDeletedPumpEventsAsync((db, token) => RemovedPumpEvents.WithdrawSuspensionsAsync(
            db, deviceEventIds, "pump_events_withdrawn", auditedSince, token));

    private async Task SettleDeletedPumpEventsAsync(Func<NocturneDbContext, CancellationToken, Task<RemovedPumpEvents.Removed>> delete)
    {
        try
        {
            await using var db = await _contexts.CreateAsync(CancellationToken.None);
            var removed = await RowsAsRead.ApartAsync(
                () => db.ExecuteInTransactionAsync(token => delete(db, token), ct: CancellationToken.None));
            await SettlePumpEventsAsync(removed, WriteOrigin.Live);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Pump suspensions were not settled after a delete of device events");
        }
    }

    /// <summary>
    /// After a delete's commit: settles the pump suspensions around the suspends and resumes removed, hands what
    /// went to <paramref name="announce"/>, settles the profile activations around those removed, and, for a live
    /// delete, runs the device-event reaction.
    /// </summary>
    private async Task SettleAfterDeleteAsync(
        Removals removed, Func<Removals, WriteOrigin, CancellationToken, Task> announce, WriteOrigin origin, CancellationToken ct)
    {
        await SettlePumpEventsAsync(removed.PumpEvents, origin);
        await announce(removed, origin, ct);
        await _profileActivationWriter.ResettleAfterRemovalAsync([.. removed.Activations], ct);
        if (origin == WriteOrigin.Live)
        {
            await _repositories.DeviceEvents.ReactToDeleteAsync(
                removed.DeletedOf(typeof(V4Models.DeviceEvent)), removed.PromotedOf(typeof(V4Models.DeviceEvent)), ct);
        }
    }

    /// <summary>Announces the rows <see cref="JoinCopiesAsync"/> kept, which hold what a person did to the copy since.</summary>
    private async Task AnnounceMergedAsync(IReadOnlyDictionary<Type, IReadOnlyList<Guid>> kept, WriteOrigin origin)
    {
        if (_changes is null || kept.Count == 0)
            return;

        await using var db = await _contexts.CreateAsync(CancellationToken.None);
        var changes = new List<RecordTypeChange>();
        foreach (var (model, rows) in kept)
            changes.Add(new RecordTypeChange(model, origin, Created: [], await RecordsOfAsync(db, model, rows), Deleted: []));
        await _changes.PublishAsync(new RecordsChanged(changes), CancellationToken.None);
    }

    private async Task AnnounceReopenedAsync(IReadOnlyCollection<Guid> reopened)
    {
        if (reopened.Count == 0)
            return;

        await using var db = await _contexts.CreateAsync(CancellationToken.None);
        await ReopenedSpans.AnnounceAsync(db, reopened, _changes, Logger);
    }

    /// <summary>
    /// Announces what a delete made around the repositories took (<see cref="AnnounceTakenAsync"/>) and, of a live one,
    /// the state spans it opened again, both as this decomposer's context reads them, so a history-clamped writer
    /// announces none its clamp hides.
    /// </summary>
    private async Task AnnounceRemovedAsync(Removals removed, WriteOrigin origin, CancellationToken ct)
    {
        await AnnounceTakenAsync(removed, origin);
        if (origin == WriteOrigin.Live)
            await AnnounceReopenedAsync(removed.ReopenedSpans);
    }

    /// <summary>
    /// Announces what a delete made around the repositories took, which report their own: of a live one, the rows that
    /// went and those reads show in their place. A delete whose rows were not materialised
    /// (<see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/>), or whose read fails, names only the tables.
    /// </summary>
    private async Task AnnounceTakenAsync(Removals removed, WriteOrigin origin)
    {
        if (_changes is null || removed.Written.Count == 0)
            return;

        var changes = new List<RecordTypeChange>();
        if (origin == WriteOrigin.Live)
        {
            try
            {
                await using var db = await _contexts.CreateAsync(CancellationToken.None);
                foreach (var model in removed.Written.Where(model => removed.DeletedOf(model).Count > 0))
                {
                    changes.Add(new RecordTypeChange(
                        model, origin, Created: [], await RecordsOfAsync(db, model, removed.ShownOf(model)),
                        await RecordsOfAsync(db, model, removed.DeletedOf(model)))
                    {
                        DeletedCopies = removed.CopiesOf(model),
                    });
                }
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                Logger.LogWarning(ex, "The rows a delete took from {Tables} could not be read", removed.Written.Select(model => model.Name));
                changes.Clear();
            }
        }

        var unnamed = RecordsChanged.Written(removed.Written.Except(changes.Where(change => change.HasRecords).Select(change => change.RecordType)));
        await _changes.PublishAsync(
            new RecordsChanged([.. changes.Where(change => change.HasRecords), .. unnamed.Changes]), CancellationToken.None);
    }

    /// <summary>The records of the rows <paramref name="ids"/> of the table of <paramref name="model"/>, deleted ones included.</summary>
    private static async Task<IReadOnlyList<object>> RecordsOfAsync(NocturneDbContext db, Type model, IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0)
            return [];
        if (model != typeof(StateSpan))
            return await DecomposedTreatmentTables.All.Single(table => table.Model == model).RecordsAsync(db, [.. ids], CancellationToken.None);
        return
        [
            .. (await db.LookUpPlannedForAsync(
                    ids.Count,
                    token => db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(token),
                    CancellationToken.None))
                .Select(StateSpanMapper.ToDomainModel),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetLegacyIdsFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var stored = new Dictionary<string, DateTime>();
        foreach (var table in DecomposedTreatmentTables.All.Where(table => !SwitchedOffRecords.Types.Contains(table.Model)))
        {
            foreach (var row in await table.StoredFromSourceAsync(db, source, from, to, ct))
                stored.TryAdd(row.LegacyId, row.At);
        }

        // A delete by source spares a span that a person moved, so it is not named as one the source can lose.
        var spans = LegacyTreatmentTables.ServedStateSpansFromSource(db, source).AsNoTracking()
            .Where(s => s.StartTimestamp >= from && s.StartTimestamp <= to);
        var moved = await DecomposedTreatmentTables.SpansMovedByAPersonAsync(db, spans, ct);
        foreach (var span in await spans.Where(s => !moved.Contains(s.Id))
                     .Select(s => new { Id = s.LegacyId!, At = s.StartTimestamp })
                     .ToListAsync(ct))
            stored.TryAdd(span.Id, span.At);

        return stored;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken ct = default)
    {
        var kept = new Dictionary<Treatment, StoredTreatmentKey>(ReferenceEqualityComparer.Instance);
        var keeps = treatments
            .Where(t => t.UnreadDoses != UnreadDoses.None)
            .Select(t => (Treatment: t, Id: LegacyIdCase.Stored(StoredUnder(t)), ClassifyTreatment(t).Keeps))
            .Where(k => k.Id is { Length: > 0 })
            .ToList();
        if (keeps.Count == 0)
            return kept;

        var times = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        await using var db = await _contexts.CreateAsync(ct);
        foreach (var table in DecomposedTreatmentTables.All)
        {
            string[] ids = [.. keeps.Where(k => k.Keeps.Contains(table.Model)).Select(k => k.Id!).Distinct(StringComparer.Ordinal)];
            if (ids.Length == 0)
                continue;

            foreach (var row in await table.StoredFromSourceAsync(db, source, ids, ct))
                times[row.LegacyId] = times.TryGetValue(row.LegacyId, out var at) ? TimeBounds.Later(at, row.At) : row.At;
        }

        foreach (var (treatment, id, _) in keeps)
        {
            if (times.TryGetValue(id!, out var at))
                kept[treatment] = new StoredTreatmentKey(id!, at);
        }

        return kept;

        // The create rewrites a treatment's id to its row's uuid; the plan still holds the id the row is stored under.
        string? StoredUnder(Treatment treatment) =>
            _identities.TryGetValue(treatment, out var identity) ? identity.Planned.Id : treatment.Id;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpansFromSourceAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await PageSpansAsync(
            LegacyTreatmentTables.OpenStateSpansFromSource(db, source, _time.GetUtcNow().UtcDateTime), after, limit, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpansFromSourceAsync(
        string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await PageSpansAsync(
            LegacyTreatmentTables.ClosedStateSpansFromSource(db, source, _time.GetUtcNow().UtcDateTime)
                .Where(s => s.StartTimestamp >= from && s.StartTimestamp < before),
            after, limit, ct);
    }

    private static async Task<IReadOnlyList<StoredTreatmentKey>> PageSpansAsync(
        IQueryable<StateSpanEntity> spans, StoredTreatmentKey? after, int limit, CancellationToken ct)
    {
        // The key reads in lower case (LegacyIdCase.Stored) where a row not yet backfilled holds it in another.
        if (after is { } last)
            spans = spans.Where(s => s.StartTimestamp > last.At
                || (s.StartTimestamp == last.At && string.Compare(s.LegacyId!.ToLower(), last.LegacyId.ToLower()) > 0));

        var rows = await spans
            .AsNoTracking()
            .OrderBy(s => s.StartTimestamp)
            .ThenBy(s => s.LegacyId!.ToLower())
            .Select(s => new
            {
                Id = s.LegacyId!,
                At = s.StartTimestamp,
                s.EndTimestamp,
                Fingerprinted = s.UpstreamFingerprint != null,
                Trio = s.Category == nameof(StateSpanCategory.Override) && s.MetadataJson != null
                    && EF.Functions.JsonContains(s.MetadataJson, LegacyTreatmentTables.TrioExerciseJson),
            })
            .Take(limit)
            .ToListAsync(ct);

        return rows.Select(r => new StoredTreatmentKey(r.Id, r.At, r.EndTimestamp == null, r.Trio, r.EndTimestamp, r.Fingerprinted)).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A connector's rows can sit under an uploader's <c>id</c> where its <c>_id</c> belongs (see
    /// <see cref="IgnoredBasePropertyModifier"/>); read by <c>_id</c>, the same treatments would otherwise be
    /// stored a second time beside them. Equivalents sharing that <c>id</c> were merged into the row of
    /// the last one written, so the row moves to the equivalent at its time
    /// (<see cref="IDecomposedTreatmentKeys.RekeyClientIdsAsync"/>).
    /// </remarks>
    public async Task<int> RekeyClientIdRecordsAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken ct = default)
    {
        List<ClientIdEquivalent> equivalents = [];
        foreach (var treatment in treatments)
        {
            if (treatment.Id is { Length: > 0 } id && TreatmentClientId.Of(treatment) is { Length: > 0 } clientId
                && LegacyIdCase.Stored(clientId) != id)
                equivalents.Add(new ClientIdEquivalent(clientId, id, treatment.Mills));
        }

        if (equivalents.Count == 0)
            return 0;

        var rekey = await _keys.RekeyClientIdsAsync(source, equivalents, ct);
        if (rekey.Written)
            await ReportWrittenAsync([.. DecomposedTreatmentTables.All.Select(t => t.Model), typeof(StateSpan)]);
        return rekey.Moved;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A connector's rows carry the <see cref="UpstreamFingerprint"/> of the document they were last
    /// written from (<see cref="UpstreamFingerprintScope"/>). A stored treatment is decomposed again
    /// by <see cref="RepublishByFingerprint"/>'s rule. A record this source holds no rows of is neither
    /// stamped nor decomposed again. A treatment the user deleted stays deleted. A treatment not yet stored
    /// that stores nothing is reported as <see cref="Writing"/> reports it, on the first sync that reads it
    /// (<see cref="SkippedTreatmentMemo"/>).
    /// <para>
    /// A treatment none of whose stored rows changed is still decomposed again when it lacks a part that went last with
    /// another document of its sync key (<see cref="IDecomposedTreatmentKeys.GetFreedSyncIdentifiersAsync"/>): that one
    /// had the part, and is gone or was re-typed. A part that went under the treatment's own id, or under that of a
    /// document among <paramref name="treatments"/> that still has it, was taken out by an edit in Nocturne, and stays
    /// out. Two documents that come in two calls are not compared so. The write is of the whole treatment, so it also puts back what
    /// such an edit changed in its other parts.
    /// </para>
    /// <para>
    /// A stored treatment <see cref="CanRepublish"/> refuses is not decomposed again: an override or a
    /// temporary target. One the source changed is selected for <see cref="RepublishSpansAsync"/> by the same rule,
    /// over the fingerprint its state span carries alone, unless it is an upstream edit of a record
    /// write-back sent, which is decomposed again whatever its type. The bolus or carbs such a treatment
    /// also writes keep the fingerprint they were written with, which the span write does not change.
    /// </para>
    /// <para>
    /// A treatment the source marks <c>isValid: false</c> is decomposed again whatever its type and its fingerprint,
    /// which does not cover the mark, while this source holds a live row of it: the write deletes it. One whose rows
    /// are all deleted already, under its id or its <see cref="ProcessableDocumentBase.UpstreamIdentifier"/>, is not
    /// selected, and a dose <see cref="Writing"/> refuses under a temp basal is selected once
    /// (<see cref="SkippedTreatmentMemo"/>).
    /// </para>
    /// <para>
    /// All of this is keyed by the id each treatment is stored under, which for a copy Nightscout
    /// re-keyed is not the <c>_id</c> it came back with, so each is first planned onto the record it
    /// names (<see cref="PlanForRepublishAsync"/>). A write-back echo is never selected, and an
    /// upstream edit of a record write-back sent always is, whichever source's fingerprints it carries.
    /// </para>
    /// <para>
    /// The row of an unread dose (<see cref="Treatment.UnreadDoses"/>) keeps the fingerprint it was written with, so
    /// a treatment that holds one is judged by its other rows (<see cref="WrittenButForKept"/>). So is one that is no
    /// span any more, whose span stays because a person moved it. With no other row, the mark has nothing to delete.
    /// </para>
    /// </remarks>
    public async Task<TreatmentRepublish> SelectForRepublishAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken ct = default)
    {
        var (pulled, echoes) = await PlanForRepublishAsync(treatments, ct);
        // Echoes alone are not published. One whose record is still to take its key is joined with the publish that gives it.
        await JoinCopiesAsync(echoes.Where(t => HasItsKey(t) && IsKnownEcho(t)), WriteOrigin.Live, ct);
        var identified = pulled.Where(t => t.Id is { Length: > 0 }).ToList();
        if (identified.Count == 0)
            return new TreatmentRepublish([], []);

        var (held, deletedByUser) = await _keys.GetHeldLegacyIdsAsync(identified.Select(t => t.Id!).ToHashSet(), ct);
        var stamped = await _keys.GetFingerprintsFromSourceAsync(source, held, ct);
        var moved = await MovedSpansAsync(
            source,
            identified.Where(t => (t.IsValid == false || !ClassifyTreatment(t).WritesSpan)
                    && stamped.TryGetValue(t.Id!, out var rows) && rows.Any(r => r.Model == typeof(StateSpan)))
                .Select(t => t.Id!),
            ct);
        string[] unheldInvalid =
        [
            .. identified.Where(t => t.IsValid == false && !held.Contains(t.Id!))
                .SelectMany(t => new[] { t.Id, t.UpstreamIdentifier })
                .OfType<string>().Distinct(StringComparer.Ordinal),
        ];
        var alreadyDeleted = unheldInvalid.Length == 0
            ? new HashSet<string>()
            : await _keys.GetDeletedLegacyIdsAsync(unheldInvalid, ct);

        var republish = new List<Treatment>();
        var spans = new List<Treatment>();
        var unchanged = new List<Treatment>();
        var inPart = new List<(Treatment Treatment, List<Type> Lacks)>();
        var byFingerprint = new RepublishByFingerprint();
        var skipped = new SkippedTreatments();
        foreach (var treatment in identified)
        {
            var id = treatment.Id!;
            var stored = held.Contains(id);
            if (treatment.IsValid == false && UpstreamEditOf(treatment) is null)
            {
                if (stamped.TryGetValue(id, out var live) && live.Any(row => !SwitchedOffRecords.Types.Contains(row.Model)))
                {
                    if (moved.Contains(id) && live.All(row => row.Model == typeof(StateSpan)))
                        continue;
                    if (!RefusedUnderTempBasal(treatment, live) || _skipped.IsFirst(_tenant.TenantId, id))
                        republish.Add(treatment);
                    continue;
                }

                if (live is not null || alreadyDeleted.Contains(id)
                    || (!stored && treatment.UpstreamIdentifier is { } identifier && alreadyDeleted.Contains(identifier)))
                    continue;
            }

            var storedAsSpan = stored && UpstreamEditOf(treatment) is null
                && ClassifyTreatment(treatment).WritesSpan;
            if (deletedByUser.Contains(id) || (!storedAsSpan && !CanRepublish(treatment, stored)))
            {
                if (!stored && !ClassifyTreatment(treatment).LeavesOut && _skipped.IsFirst(_tenant.TenantId, id))
                    skipped.Add(treatment, ClassifyTreatment(treatment));
                continue;
            }

            var fingerprint = UpstreamFingerprint(treatment);
            var rows = (stamped.GetValueOrDefault(id) ?? [])
                .Where(f => (!storedAsSpan || f.Model == typeof(StateSpan)) && !StoredFingerprint.IsKeptForSplit(f.Fingerprint))
                .ToList();
            if (moved.Contains(id) && rows.Exists(f => f.Model != typeof(StateSpan)))
                rows.RemoveAll(f => f.Model == typeof(StateSpan));
            if (!stored || UpstreamEditOf(treatment) is not null)
                republish.Add(treatment);
            else if (!stamped.ContainsKey(id))
                continue;
            // Rows without a fingerprint do not say which version of the document they hold, and the copy may hold a newer one.
            else if (CopiesOf([treatment]).Count > 0 && rows.TrueForAll(f => f.Fingerprint is null))
                (storedAsSpan ? spans : republish).Add(treatment);
            else if (!byFingerprint.ShouldWrite(id, [.. rows.Select(f => f.Fingerprint)], fingerprint))
            {
                var lacks = string.IsNullOrEmpty(treatment.SyncIdentifier)
                    ? []
                    : ClassifyTreatment(treatment).Tables.Except(rows.Select(f => f.Model)).ToList();
                if (lacks.Count > 0)
                    inPart.Add((treatment, lacks));
                else
                    unchanged.Add(treatment);
            }
            else if (!WrittenButForKept(treatment, rows, fingerprint))
                (storedAsSpan ? spans : republish).Add(treatment);
        }

        if (inPart.Count > 0)
        {
            var freed = await _keys.GetFreedSyncIdentifiersAsync(
                source, inPart.Select(p => p.Treatment.SyncIdentifier!).ToHashSet(StringComparer.Ordinal), ct);
            bool Offers(string id, Type table) => treatments.Any(t =>
                t.Id == id && t.IsValid != false && ClassifyTreatment(t).Tables.Contains(table));
            foreach (var (treatment, lacks) in inPart)
                (lacks.Any(table => freed.TryGetValue((table, treatment.SyncIdentifier!), out var other)
                        && other != treatment.Id && !Offers(other, table))
                    ? republish : unchanged).Add(treatment);
        }

        await LeaveRetypedPumpEventsAsync(republish, held, ct);
        await TakePendingFoodAsync(republish, unchanged, ct);

        // Before the stamp, which can throw: the memo already holds these as reported.
        skipped.Log(Logger);
        await byFingerprint.StampAsync(baselines => _keys.StampUnfingerprintedAsync(source, baselines, ct));

        await JoinCopiesAsync(unchanged.Concat(identified.Where(t => deletedByUser.Contains(t.Id!))), WriteOrigin.Live, ct);

        var named = republish.Concat(unchanged).ToHashSet<Treatment>(ReferenceEqualityComparer.Instance);
        return new TreatmentRepublish(republish, spans)
        {
            Echoes = echoes,
            Unchanged = unchanged,
            Unwritten = [.. identified.Where(t => !named.Contains(t))],
        };
    }

    /// <summary>Those of <paramref name="legacyIds"/> under which <paramref name="source"/> holds a span that a person moved.</summary>
    private async Task<HashSet<string>> MovedSpansAsync(string source, IEnumerable<string> legacyIds, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        if (forms.Length == 0)
            return [];

        await using var db = await _contexts.CreateAsync(ct);
        var spans = LegacyTreatmentTables.ServedStateSpansFromSource(db, source).AsNoTracking()
            .Where(s => forms.Contains(s.LegacyId!));
        var moved = await DecomposedTreatmentTables.SpansMovedByAPersonAsync(db, spans, ct);
        return [.. (await spans.Where(s => moved.Contains(s.Id)).Select(s => s.LegacyId!).ToListAsync(ct))
            .Select(id => LegacyIdCase.Stored(id)!)];
    }

    /// <summary>
    /// Takes out of <paramref name="republish"/> each stored pump suspend or resume that is <paramref name="held"/> as an
    /// event of another type: written, it would leave the suspensions what the event gave them as that type.
    /// </summary>
    private async Task LeaveRetypedPumpEventsAsync(List<Treatment> republish, IReadOnlySet<string> held, CancellationToken ct)
    {
        var pumpEvents = republish.Where(t => t.IsValid != false && held.Contains(t.Id!) && UpstreamEditOf(t) is null)
            .Select(t => (Treatment: t, Type: ClassifyTreatment(t).ParsedDeviceEventType))
            .Where(e => e.Type is { } type && V4Models.PumpSuspensionEvents.Types.Contains(type))
            .ToList();
        if (pumpEvents.Count == 0)
            return;

        var stored = await _repositories.DeviceEvents.GetByLegacyIdsAsync(pumpEvents.Select(e => e.Treatment.Id!), ct);
        var retyped = pumpEvents.Where(e => StoredUnder(stored, e.Treatment.Id)?.EventType != e.Type)
            .Select(e => e.Treatment).ToHashSet<Treatment>(ReferenceEqualityComparer.Instance);
        republish.RemoveAll(retyped.Contains);
    }

    /// <summary>
    /// Moves to <paramref name="republish"/> each of <paramref name="unchanged"/> whose carbs are stored without the food line
    /// that was to follow them (<see cref="UploadedFoodLabel.IsPending"/>).
    /// </summary>
    private async Task TakePendingFoodAsync(List<Treatment> republish, List<Treatment> unchanged, CancellationToken ct)
    {
        var ids = unchanged.Where(t => UploadedFoodLabel.Read(t.FoodType) is not null).Select(t => t.Id!).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
            return;

        var pending = (await _repositories.CarbIntakes.GetByLegacyIdsAsync(ids, ct))
            .Where(UploadedFoodLabel.IsPending).Select(carbs => carbs.LegacyId).ToHashSet(StringComparer.Ordinal);
        republish.AddRange(unchanged.Where(t => pending.Contains(t.Id)));
        unchanged.RemoveAll(t => pending.Contains(t.Id));
    }

    /// <summary>
    /// Whether <see cref="Writing"/> refuses <paramref name="treatment"/>, a dose, under the temp basal among the live
    /// <paramref name="rows"/> of its legacy id.
    /// </summary>
    private bool RefusedUnderTempBasal(Treatment treatment, IEnumerable<StoredFingerprint> rows)
    {
        var c = ClassifyTreatment(treatment);
        return !ExtendedBolusPart.IsComboBolus(treatment.EventType) && WritesDoseAlone(c) && !LeavesTempBasalUnread(treatment)
            && rows.Any(r => r.Model == typeof(V4Models.TempBasal) && r.Fingerprint != StoredFingerprint.KeptForUnread);
    }

    /// <summary>
    /// Whether <paramref name="treatment"/> holds an unread dose, or one the pull leaves as it is
    /// (<see cref="SwitchedOffRecords"/>), and nothing else is left to write of it: every one of
    /// its <paramref name="rows"/> but those it keeps carries the current <paramref name="fingerprint"/>, or there is no
    /// other and it writes none. A temp basal it keeps counts until it is marked
    /// (<see cref="ReplaceableTempBasalsAsync"/>).
    /// </summary>
    private bool WrittenButForKept(Treatment treatment, IReadOnlyList<StoredFingerprint> rows, string fingerprint)
    {
        if (treatment.UnreadDoses == UnreadDoses.None && SwitchedOffRecords.Types.Count == 0)
            return false;

        var c = WithoutCarbsOfCalculation(treatment, ClassifyTreatment(treatment), rows.Select(r => r.Model).ToHashSet());
        var others = rows
            .Where(r => !c.Keeps.Contains(r.Model)
                || (r.Model == typeof(V4Models.TempBasal) && LeavesTempBasalUnread(treatment)
                    && r.Fingerprint != StoredFingerprint.KeptForUnread))
            .ToList();
        return others.Count > 0 ? others.All(r => KeptFieldsFingerprint.Names(r.Fingerprint, fingerprint)) : c.ProducesNothing;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each span is built as <see cref="DecomposeBatchAsync"/> builds it, and a treatment that cannot be
    /// mapped writes nothing. The ends it takes are <see cref="IStateSpanService.RewriteFromUpstreamAsync"/>'s.
    /// </remarks>
    public async Task<IReadOnlyList<Treatment>> RepublishSpansAsync(
        string source, IReadOnlyList<Treatment> treatments, WriteOrigin origin, CancellationToken ct = default)
    {
        var spans = new List<StateSpan>(treatments.Count);
        foreach (var treatment in treatments)
        {
            var c = ClassifyTreatment(treatment);
            try
            {
                if (BuildSpan(treatment, c) is { } span)
                    spans.Add(span);
            }
            catch (TreatmentMappingException ex)
            {
                Logger.LogWarning(ex, "Kept treatment {LegacyId} as stored: its upstream edit cannot be mapped",
                    treatment.Id);
            }
        }

        await PrepareCopiesAsync(treatments, ct);
        var written = await _stateSpanService.RewriteFromUpstreamAsync(source, spans, origin, ct);
        if (written.Count == 0)
            return [];

        var rewritten = written.ToHashSet(StringComparer.Ordinal);
        List<Treatment> stored = [.. treatments.Where(t => t.Id is { } id && rewritten.Contains(id))];
        await JoinCopiesAsync(stored, origin, CancellationToken.None);
        return stored;
    }

    /// <summary>
    /// Plans each treatment onto the record it names and rewrites its id to that record's id, without
    /// writing anything: a record with no legacy id is only given the id it is named by when the
    /// treatment is published (<see cref="ResolveStoredIdentitiesAsync"/>), which carries the plan
    /// out rather than making it again.
    /// </summary>
    /// <returns>The treatments that are not write-back echoes, and those that are.</returns>
    private async Task<(IReadOnlyList<Treatment> Pulled, IReadOnlyList<Treatment> Echoes)> PlanForRepublishAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        await SettleIdentitiesAsync(treatments, ct);

        var unplanned = treatments.Where(t => !_identities.TryGetValue(t, out _)).ToList();
        foreach (var (treatment, planned) in await PlanAsync(unplanned, ct))
        {
            treatment.Id = planned.Id;
            _identities.AddOrUpdate(treatment, new StoredIdentity(planned));
        }

        await GatherCopiesAsync(treatments.Where(HasItsKey), ct);
        var byEcho = treatments.ToLookup(t => _identities.TryGetValue(t, out var identity) && identity.Planned.Echo);
        return ([.. byEcho[false]], [.. byEcho[true]]);
    }

    /// <summary>
    /// The <see cref="DecomposerBase.Fingerprint"/> of an upstream treatment. A treatment that
    /// classifies as a profile switch also hashes its percentage, timeshift and embedded profile, and one
    /// that carries a <c>location</c> or <c>arrow</c> hashes both, a Combo Bolus its extended part, so one stored
    /// before that part was is written again when it is read again, as is a temp basal whose rate or length was worked
    /// out from the dose sent with it or from an insulin of 0, and one with <see cref="Treatment.UnreadDoses"/>
    /// hashes which, so a treatment without them keeps the fingerprint its rows were stamped with, and an unread
    /// dose is told from a removed one. The fields it only keeps are a part of their own
    /// (<see cref="KeptFieldsFingerprint"/>).
    /// </summary>
    internal static string UpstreamFingerprint(Treatment t)
    {
        object?[] fields =
        [
            t.EventType, t.CreatedAt, t.Mills, t.EnteredBy, t.Insulin, t.Carbs, t.Protein, t.Fat,
            t.AbsorptionTime, t.Glucose, t.GlucoseType, t.Units, t.DurationWithAnyInsulin, HashedAbsolute(t), t.RateWithAnyInsulin,
            t.Percent, t.Notes, t.Reason, t.TargetTop, t.TargetBottom, t.Profile, t.PreBolus,
            t.SplitNow, t.SplitExt, t.BolusType, t.Automatic, t.InsulinDelivered, t.InsulinProgrammed,
        ];
        if (EffectiveProfileSwitch.IsAnySwitch(t))
            fields = [.. fields, t.Percentage, t.Timeshift, t.ProfileJson];
        if (t.Location is not null || t.Arrow is not null)
            fields = [.. fields, t.Location, t.Arrow];
        if (ExtendedBolusPart.Of(t) is { } extended)
            fields = [.. fields, extended.Rate, extended.DurationMs, t.EnteredInsulin];
        if (TreatmentTypes.IsTempBasal(t.EventType) && (TreatmentFallbackKey.HoldsFood(t) || t.Insulin is <= 0)
            && (t.Rate != t.RateWithAnyInsulin || t.Duration != t.DurationWithAnyInsulin))
            fields = [.. fields, "dose beside"];
        if (t.UnreadDoses != UnreadDoses.None)
            fields = [.. fields, $"unread {t.UnreadDoses}"];

        return KeptFieldsFingerprint.Append(Fingerprint(fields), t);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetDeletedByUserAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return new HashSet<string>();

        return (await _keys.GetHeldLegacyIdsAsync(legacyIds, ct)).DeletedByUser;
    }

    /// <summary>
    /// Whether decomposing <paramref name="treatment"/> again is safe and worthwhile. An upstream edit
    /// always is: it is decomposed as the crawl decomposes it, and one that stores nothing removes its
    /// record (<see cref="Writing"/>). Otherwise a treatment that stores nothing is not, unless it is stored and holds
    /// an unread dose: its other parts may be gone. Nor is a <paramref name="stored"/> override or temporary target,
    /// which would reset its span's end. A stored profile switch is decomposed again:
    /// <see cref="ProfileActivationWriter"/> rewrites its row in place and settles the ends of its neighbours. So is a
    /// pump suspend or resume: what it gave the suspensions moves with it (<see cref="RemovedPumpEvents.MoveAsync"/>).
    /// </summary>
    internal bool CanRepublish(Treatment treatment, bool stored)
    {
        if (UpstreamEditOf(treatment) is not null)
            return true;

        var c = ClassifyTreatment(treatment);
        if (c.ProducesNothing)
            return stored && c.Keeps.Count > 0;

        return !stored || !c.WritesSpan;
    }

    /// <summary>The window <see cref="BulkDeleteAsync"/> sweeps for <paramref name="find"/>, or null when it refuses the find.</summary>
    private (DateTime? From, DateTime? To)? WindowOf(string? find)
    {
        var findQuery = Core.Models.Queries.FindQuery.Parse(find);

        if (findQuery.IsEmpty)
        {
            Logger.LogWarning("BulkDelete refused: the find has no conditions");
            return null;
        }

        // This sweep deletes every record type in the window, so it can only honor pure
        // time-range queries. Field-filtered deletes must resolve matches through the filtered
        // read path (TreatmentService.DeleteTreatmentsAsync) — deleting here would wipe
        // non-matching records.
        if (findQuery.HasFieldFilters)
        {
            Logger.LogWarning("BulkDelete refused: the find carries field filters the by-time sweep cannot honor");
            return null;
        }

        if (!findQuery.TryGetTimeWindow(out var from, out var to))
            return null;

        if (from is null && to is null)
        {
            Logger.LogWarning("BulkDelete refused: the find has no parseable time range");
            return null;
        }

        return (from, to);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTreatmentRow>> GetRowsInWindowAsync(string? find, CancellationToken ct = default)
    {
        if (WindowOf(find) is not var (from, to))
            return [];

        await using var db = await _contexts.CreateAsync(ct);
        List<StoredTreatmentRow> rows = [];
        foreach (var table in DecomposedTreatmentTables.All)
            rows.AddRange((await table.IdsInWindowAsync(db, from, to, ct)).Select(id => new StoredTreatmentRow(table.Model, id)));
        rows.AddRange((await LegacyTreatmentTables.ServedStateSpansInWindow(db, from, to).Select(s => s.Id).ToListAsync(ct))
            .Select(id => new StoredTreatmentRow(typeof(StateSpan), id)));
        return rows;
    }

    /// <inheritdoc />
    public async Task<long> BulkDeleteAsync(string? find, WriteOrigin origin, CancellationToken ct = default)
    {
        if (WindowOf(find) is not var (from, to))
            return 0;

        await using var db = await _contexts.CreateAsync(ct);
        var scope = $"timestamp={from:O}..{to:O}";

        // Read apart: a delete over the materialization cap gives back no ids.
        var activationIds = await DecomposedTreatmentTables.All
            .Single(t => t.Model == typeof(V4Models.ProfileActivation))
            .IdsInWindowAsync(db, from, to, ct);

        // The served state spans go with the records: a window read serves them, so a window
        // delete that left them would leave them served.
        var (total, removed) = await db.ExecuteInTransactionAsync(async token =>
        {
            var pumpEventIds = await RemovedPumpEvents.Folded(db.DeviceEvents.AsNoTracking().InWindow(from, to))
                .Select(e => e.Id).ToListAsync(token);
            // A Note, a calculation or an extended bolus served as part of another record is not counted apart.
            var servedBeside = await LegacyTreatmentTables.NotesServedWithAnotherRecord(db)
                    .InWindow(from, to)
                .LongCountAsync(token)
                + await LegacyTreatmentTables.CalculationsServedWithDose(db)
                    .InWindow(from, to)
                .LongCountAsync(token)
                + await LegacyTreatmentTables.ExtendedBolusesServedWithDose(db)
                    .InWindow(from, to)
                .LongCountAsync(token);
            var removed = new Removals();
            foreach (var table in DecomposedTreatmentTables.All)
                removed.Add(table.Model, await table.SoftDeleteInWindowAsync(db, from, to, _auditContext, scope, token));
            removed.Add(typeof(StateSpan), await db.AuditedSoftDeleteNamingRowsAsync(
                LegacyTreatmentTables.ServedStateSpansInWindow(db, from, to), _auditContext, scope, ct: token));
            removed.PumpEvents = await RemovedPumpEvents.DeleteSuspensionsAsync(
                db, pumpEventIds, scope, DuplicateDelete.EveryCopy, token);
            return (removed.Count - servedBeside, removed);
        }, ct: ct);

        await SettlePumpEventsAsync(removed.PumpEvents, origin);
        await AnnounceRemovedAsync(removed, origin, ct);
        await _profileActivationWriter.ResettleAfterRemovalAsync(activationIds, ct);
        Logger.LogInformation("BulkDelete: removed {Total} v4 treatment records from={From} to={To}", total, from, to);
        return total;
    }

    /// <summary>
    /// Announces the types a write here made around the repositories, which report their own writes,
    /// after its commit: the rows are not materialised, so the change names no record. A delete names
    /// only the tables that lost rows: each type named moves its facts and starts their evaluation.
    /// </summary>
    private Task ReportWrittenAsync(IEnumerable<Type> models)
    {
        Type[] written = [.. models];
        return written.Length == 0 ? Task.CompletedTask : _changes.PublishWrittenAsync(written);
    }
}
