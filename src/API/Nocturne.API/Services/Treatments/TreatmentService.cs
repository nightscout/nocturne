using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Authorization;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// <see cref="ITreatmentService"/>, the legacy treatment module's one public face. Reads are served through <see cref="ITreatmentCache"/>
/// with fallback to <see cref="ITreatmentStore"/>; every legacy treatment write goes through here, to
/// <see cref="ITreatmentStore"/> or <see cref="ITreatmentDecomposer"/>, with event notification via
/// <see cref="IDataEventSink{T}"/>.
/// </summary>
/// <seealso cref="ITreatmentService"/>
/// <seealso cref="ITreatmentStore"/>
/// <seealso cref="ITreatmentDecomposer"/>
/// <seealso cref="IobCalculator"/>
/// <seealso cref="CobCalculator"/>
internal class TreatmentService : ITreatmentService
{
    private readonly ITreatmentStore _store;
    private readonly ITreatmentDecomposer _decomposer;
    private readonly ITreatmentCache _cache;
    private readonly IDataEventSink<Treatment> _events;
    private readonly ILogger<TreatmentService> _logger;
    private readonly IDocumentProcessingService _processing;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly ITreatmentUpstreamDeletion? _upstreamDeletion;
    private readonly IServiceProvider? _services;
    private readonly HiddenTreatmentCopies? _hiddenCopies;
    private readonly OverlappingWrites? _overlapping;
    private readonly ServedTreatmentEvents _told;
    private readonly V4TreatmentChanges? _meals;
    private readonly ServedRowChanges? _rowChanges;
    private readonly TreatmentTelling? _telling;

    /// <summary>
    /// Initializes a new instance of <see cref="TreatmentService"/>.
    /// </summary>
    /// <param name="store">The treatment store for query and write operations.</param>
    /// <param name="decomposer">The treatment decomposer for patch and bulk delete operations.</param>
    /// <param name="cache">The treatment cache for read-through caching.</param>
    /// <param name="events">The event sink for broadcasting create/update/delete events.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="processing">Settles the time a patch of <c>created_at</c> gives.</param>
    /// <param name="rejected">Keeps the treatments a create refused; none in tests that do not look.</param>
    /// <param name="upstreamDeletion">None where no write-back connector is installed.</param>
    /// <param name="services">The request's services; none in tests that send no history-clamped writer.</param>
    /// <param name="hiddenCopies">Told of the record changes of the service's scope; none in tests that link no copies.</param>
    /// <param name="overlapping">The writes that overlap this scope's; none in tests of one write.</param>
    /// <param name="meals">Sends the meals that do not go upstream as one document; none in tests that send none.</param>
    /// <param name="rowChanges">Announces the writes that name rows; none in tests that do not look.</param>
    /// <param name="telling">Told that this service tells of its own writes; none in tests where no one else would.</param>
    public TreatmentService(
        ITreatmentStore store,
        ITreatmentDecomposer decomposer,
        ITreatmentCache cache,
        IDataEventSink<Treatment> events,
        ILogger<TreatmentService> logger,
        IDocumentProcessingService processing,
        IRejectedUploadRecorder? rejected = null,
        ITreatmentUpstreamDeletion? upstreamDeletion = null,
        IServiceProvider? services = null,
        HiddenTreatmentCopies? hiddenCopies = null,
        OverlappingWrites? overlapping = null,
        V4TreatmentChanges? meals = null,
        ServedRowChanges? rowChanges = null,
        TreatmentTelling? telling = null)
    {
        _meals = meals;
        _rowChanges = rowChanges;
        _overlapping = overlapping;
        _telling = telling;
        _told = new ServedTreatmentEvents(
            events, overlapping, rows => store.ReadServedRowsAsync(rows, CancellationToken.None),
            (copies, besideStored) => store.ReadReshapedAsync(copies, besideStored, CancellationToken.None), logger,
            rows => store.ReadWithheldFromLoopsAsync(rows, CancellationToken.None));
        _hiddenCopies = hiddenCopies;
        _services = services;
        _rejected = rejected;
        _upstreamDeletion = upstreamDeletion;
        _store = store;
        _decomposer = decomposer;
        _cache = cache;
        _events = events;
        _logger = logger;
        _processing = processing;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        string? find = null, int? count = null, int? skip = null,
        CancellationToken cancellationToken = default)
    {
        var query = new TreatmentQuery
        {
            Find = find,
            Count = count ?? LegacyReadLimits.DefaultTreatmentCount(find),
            Skip = skip ?? 0
        };

        var cached = await _cache.GetOrComputeAsync(
            query,
            () => _store.QueryAsync(query, cancellationToken),
            cancellationToken);

        return cached ?? await _store.QueryAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        int count, int skip = 0, CancellationToken cancellationToken = default)
    {
        return await GetTreatmentsAsync(null, count, skip, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Treatment?> GetTreatmentByIdAsync(
        string id, CancellationToken cancellationToken = default)
    {
        return await _store.GetByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Treatment?> GetTreatmentToEditAsync(string id, CancellationToken cancellationToken = default) =>
        _store.GetToEditAsync(id, cancellationToken);

    /// <inheritdoc />
    public Task<Treatment?> GetWholeTreatmentToEditAsync(string id, CancellationToken cancellationToken = default) =>
        _store.GetWholeToEditAsync(id, cancellationToken);

    /// <inheritdoc />
    public async Task<Treatment?> GetUploadedTreatmentAsync(string id, CancellationToken cancellationToken = default) =>
        (await _store.GetUploadAsync(id, cancellationToken))?.Treatment;

    /// <inheritdoc />
    public Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(long mills, CancellationToken cancellationToken = default) =>
        _store.GetUploadsAtAsync([mills], cancellationToken);

    /// <inheritdoc />
    public Task<Treatment?> GetLatestTreatmentOfTypeAsync(
        string eventType, long fromMills, long toMills, CancellationToken cancellationToken = default) =>
        _store.GetLatestOfTypeAsync(eventType, fromMills, toMills, cancellationToken);

    /// <inheritdoc />
    public Task<string> GetCurrentTreatmentIdAsync(string id, CancellationToken cancellationToken = default) =>
        _store.GetCurrentIdAsync(id, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> IsTreatmentDeletedByUserAsync(
        string id, CancellationToken cancellationToken = default)
        => (await _store.GetTombstonesAsync(id, cancellationToken)).Any(t => t.DeletedByUser);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTombstone>> GetTreatmentTombstonesAsync(
        string id, CancellationToken cancellationToken = default)
        => _store.GetTombstonesAsync(id, cancellationToken);

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> QueryTreatmentsAsync(
        TreatmentQuery query, CancellationToken cancellationToken = default) =>
        await _store.QueryAsync(query, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(
        long fromMills, long toMills, CancellationToken cancellationToken = default) =>
        _store.GetDosesByRangeAsync(fromMills, toMills, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetTreatmentsByRangeAsync(
        long fromMills, long toMills, CancellationToken cancellationToken = default)
    {
        return await _store.GetByRangeAsync(fromMills, toMills, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string?> FindSameEventIdAsync(
        Treatment treatment, bool upload, CancellationToken cancellationToken = default)
    {
        var stored = await FindSameEventAsync(treatment, _store, upload, cancellationToken);
        return stored is null ? null : IdOfMatch(stored, upload);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Treatment, string>> FindSameEventIdsAsync(
        IReadOnlyCollection<Treatment> treatments, bool upload, CancellationToken cancellationToken = default) =>
        (await FindSameEventsAsync(treatments, _store, upload, cancellationToken))
        .ToDictionary(match => match.Key, match => IdOfMatch(match.Value, upload));

    private static string IdOfMatch(Treatment stored, bool upload) =>
        upload && stored.RecordId is { } recordId ? recordId.ToString() : stored.Id!;

    /// <inheritdoc />
    /// <remarks>
    /// For a history-clamped caller the switch is looked for in a scope that reads as no one
    /// (<see cref="TenantJobScope"/>), as its write reaches a hidden record too, and only the answer leaves it.
    /// </remarks>
    public async Task<bool> ReachesAProfileSwitchAsync(
        IReadOnlyCollection<Treatment> written, IReadOnlyCollection<string> ids, bool create,
        CancellationToken cancellationToken = default)
    {
        string[] named =
        [
            .. ids.Where(id => !string.IsNullOrWhiteSpace(id))
                .Concat(written.SelectMany(TreatmentDecomposer.IdentitiesOf))
                .Distinct(StringComparer.Ordinal),
        ];
        if (named.Length == 0)
            return false;

        if (_services?.GetService<ICategoryReadContext>() is not { IsHistoryClamped: true })
            return await _store.NamesAProfileSwitchAsync(named, create, cancellationToken);

        await using var job = TenantJobScope.Open(
            _services, _services.GetRequiredService<ITenantAccessor>().Context, SameEventActor);
        return await job.ServiceProvider.GetRequiredService<ITreatmentStore>().NamesAProfileSwitchAsync(named, create, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// It is written under the legacy id of the stored treatment with the client ids it keeps
    /// (<see cref="TreatmentClientId.KeepStored"/>), split as <see cref="CreateV1TreatmentsAsync"/> splits it. A
    /// POST's replace is an upload, as <see cref="ReplaceV1TreatmentAsync"/> writes a shown treatment, and a PUT's is
    /// an edit, as <see cref="UpdateV1TreatmentAsync"/> writes one. The answer is as <see cref="HiddenMatchEcho"/>
    /// says. One <see cref="FindHiddenAsync"/> leaves out is stored again.
    /// </remarks>
    public async Task<Treatment?> ReplaceHiddenSameEventAsync(
        Treatment treatment, bool upload, CancellationToken cancellationToken = default)
    {
        if (await FindHiddenAsync(
                EarliestOf(treatment), store => FindSameEventAsync(treatment, store, upload, cancellationToken), cancellationToken) is not { } stored)
            return null;

        var over = WrittenOver(treatment, stored, stored.LegacyId);
        SettleLengthOver(over, stored);
        over.LeavesCarbs = TreatmentFallbackKey.LeavesCarbs(over);
        // Stryker disable once Conditional,Boolean : only HistoryClampedResendIntegrationTests reaches this path, whose PUT and POST cases pin each mode and the split
        var written = await CreateAsync(
            [over], splitPreBolus: true, WriteOrigin.Live,
            upload ? TreatmentWriteMode.Upload : TreatmentWriteMode.Edit, cancellationToken);
        return HiddenMatchEcho(written, treatment, stored);
    }

    /// <inheritdoc />
    public bool MayRepeatHidden(Treatment treatment) => CanBeHidden(EarliestOf(treatment));

    private static long EarliestOf(Treatment treatment) =>
        Math.Min(treatment.Mills, PreBolusSplit.AsStored(treatment).Mills);

    /// <inheritdoc />
    public Task<Treatment?> FindRepeatedDocumentAsync(Treatment treatment, CancellationToken cancellationToken = default) =>
        FindRepeatedDocumentAsync(treatment, _store, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Written as <see cref="ReplaceHiddenSameEventAsync"/> writes a POST, but whole.
    /// </remarks>
    public async Task<Treatment?> ReplaceHiddenDocumentAsync(
        Treatment treatment, Func<Treatment, bool> mayReplace, CancellationToken cancellationToken = default)
    {
        if (await FindHiddenAsync(
                treatment.Mills, store => FindRepeatedDocumentAsync(treatment, store, cancellationToken), cancellationToken) is not { } stored
            || !mayReplace(stored))
            return null;

        var over = WrittenOver(treatment, stored, stored.LegacyId);
        over.LeavesCarbs = TreatmentFallbackKey.LeavesCarbsOf(over, stored);
        var written = await CreateAsync(
            [over], splitPreBolus: false, WriteOrigin.Live, TreatmentWriteMode.Upload, cancellationToken);
        return written.Rejected is [{ Reason: var reason }]
            ? throw new TreatmentRefusedException(reason)
            : HiddenMatchEcho(written, treatment, stored);
    }

    /// <inheritdoc cref="ITreatmentService.FindRepeatedDocumentAsync"/>
    private static async Task<Treatment?> FindRepeatedDocumentAsync(
        Treatment treatment, ITreatmentStore store, CancellationToken cancellationToken)
    {
        // A time and an event type name no treatment to delete (V1 TreatmentsController.ReplaceSameEventAsync).
        if (treatment.IsValid == false || treatment.Mills <= 0 || !RepresentableInstant.Holds(treatment.Mills))
            return null;

        var typed = treatment.ShallowCopy();
        typed.EventType = UntypedTreatment.TypeOf(treatment);
        var uploads = await store.GetUploadsAtAsync([treatment.Mills], cancellationToken);
        if (uploads.Count == 0)
            return null;

        IReadOnlyList<Treatment> ofTheApp = [.. TreatmentFallbackKey.OfTheApp(typed, uploads).OrderBy(DoseDistance)];
        var own = await FindUploadBesideDoseAsync(ofTheApp)
            ?? ofTheApp.FirstOrDefault(IsRepeated)
            ?? await FindUploadBesideDoseAsync(uploads.OrderByDescending(IsOfTheUploader).ThenBy(DoseDistance));
        var served = (await store.GetByRangeAsync(treatment.Mills, treatment.Mills, cancellationToken)).Where(IsRepeated);
        // A part of the upload that reads show apart from its dose is sent again as they show it.
        return own is null
            ? served.OrderByDescending(IsOfTheUploader).ThenBy(DoseDistance).FirstOrDefault()
            : served.FirstOrDefault(part => own.LegacyId is { Length: > 0 } && part.LegacyId == own.LegacyId && DoseDistance(part) == 0) ?? own;

        bool IsOfTheUploader(Treatment stored) => TreatmentFallbackKey.IsSameUploader(typed, stored);

        int DoseDistance(Treatment stored) => TreatmentFallbackKey.DoseDistance(typed, stored);

        bool IsRepeated(Treatment stored) =>
            EffectiveProfileSwitch.AreAlike(typed, stored) && TreatmentFallbackKey.IsSameV3Document(typed, stored);

        // The first upload that the treatment repeats with its dose. A dose sent as a profile switch is served as no switch.
        async Task<Treatment?> FindUploadBesideDoseAsync(IEnumerable<Treatment> stored)
        {
            var asServed = typed.ShallowCopy();
            foreach (var dose in stored)
            {
                asServed.EventType = dose.EventType;
                if (TreatmentFallbackKey.IsSameV3Document(asServed, dose)
                    && await UploadBesideDoseAsync(store, dose, typed.EventType, cancellationToken) is { } upload)
                    return upload;
            }

            return null;
        }
    }

    /// <inheritdoc />
    public Task<Treatment?> GetUploadBesideDoseAsync(
        Treatment dose, string? eventType, CancellationToken cancellationToken = default) =>
        UploadBesideDoseAsync(_store, dose, eventType, cancellationToken);

    private static async Task<Treatment?> UploadBesideDoseAsync(
        ITreatmentStore store, Treatment stored, string? eventType, CancellationToken cancellationToken) =>
        eventType is not null && stored.EventType != eventType && (stored.Insulin is > 0 || TreatmentFallbackKey.HoldsFood(stored))
            ? await store.GetUploadBesideDoseAsync(stored, eventType, cancellationToken)
            : null;

    /// <summary>
    /// What <paramref name="find"/> finds in a scope that reads as no one (<see cref="TenantJobScope"/>), for a caller whose
    /// history clamp can hide a treatment at <paramref name="earliest"/>; null for any other. Only the match decision may
    /// read it.
    /// </summary>
    /// <remarks>
    /// Null too for one that a write under its legacy id cannot replace. One stored through v4 has no such id. Carbs and a
    /// calculation served apart from the bolus they were sent with share its id, so the write would drop the bolus. A profile switch the clamp
    /// hides is kept as stored by <see cref="ITreatmentDecomposer"/>, so the answer would name a change that was lost.
    /// </remarks>
    private async Task<Treatment?> FindHiddenAsync(
        long earliest, Func<ITreatmentStore, Task<Treatment?>> find, CancellationToken cancellationToken)
    {
        if (!CanBeHidden(earliest))
            return null;

        await using var job = TenantJobScope.Open(
            _services!, _services!.GetRequiredService<ITenantAccessor>().Context, SameEventActor);
        return await find(job.ServiceProvider.GetRequiredService<ITreatmentStore>()) is { LegacyId: { Length: > 0 } key } found
            && !EffectiveProfileSwitch.IsAnySwitch(found) && (found.Insulin is not null || !await SharesItsIdAsync(found, key))
            ? found
            : null;

        async Task<bool> SharesItsIdAsync(Treatment part, string key)
        {
            var isCalculation = part.EventType == TreatmentTypes.BolusWizard;
            if ((isCalculation || TreatmentFallbackKey.HoldsFood(part))
                && await job.ServiceProvider.GetRequiredService<IBolusRepository>().GetByLegacyIdAsync(key, cancellationToken) is not null)
                return true;
            return isCalculation
                && await job.ServiceProvider.GetRequiredService<ICarbIntakeRepository>().GetByLegacyIdAsync(key, cancellationToken) is { } carbs
                && carbs.Id != part.RecordId && carbs.Id != part.CarbsRecordId;
        }
    }

    private bool CanBeHidden(long earliest) =>
        _services?.GetService<ICategoryReadContext>() is { IsHistoryClamped: true }
        && earliest <= (_services.GetRequiredService<TimeProvider>().GetUtcNow() - WindowSurelyShown).ToUnixTimeMilliseconds();

    /// <summary>The window of the history clamp, less the most the clocks of this server and the database may differ.</summary>
    private static readonly TimeSpan WindowSurelyShown = HistoryClamp.Window - TimeSpan.FromMinutes(5);

    /// <summary>
    /// <paramref name="treatment"/> as it is written over a stored one: under <paramref name="key"/>, keeping the
    /// client ids <paramref name="stored"/> holds (<see cref="TreatmentClientId.KeepStored"/>).
    /// </summary>
    private static Treatment WrittenOver(Treatment treatment, Treatment stored, string? key)
    {
        var meal = OwnCopy(treatment);
        TreatmentClientId.KeepStored(meal, stored);
        meal.Id = key;
        return meal;
    }

    /// <summary>The audit actor of the read that matches a re-sent treatment to one the writer's history clamp hides.</summary>
    private const string SameEventActor = "treatment-same-event";

    /// <summary>
    /// The answer to a treatment written over a stored one the writer's history clamp hides: the treatment as
    /// written, under the stored one's id, as Nightscout and an unclamped writer are answered. It is the one stored value
    /// a clamped writer is answered
    /// (<see cref="Infrastructure.Data.Extensions.HistoryClampLiftExtensions"/>).
    /// </summary>
    private static Treatment? HiddenMatchEcho(BulkWrite<Treatment> written, Treatment sent, Treatment stored)
    {
        // Stryker disable once Linq : only HistoryClampedResendIntegrationTests reaches this path, and a write of one treatment lands one
        if (TreatmentEcho.InSubmittedOrder(written).FirstOrDefault() is not { } echo)
            return null;

        TreatmentClientId.DropKept(echo, TreatmentClientId.AllOf(sent));
        // The write names it by its key, which reads do not serve for a state span or for one that was refused.
        echo.Id = stored.Id;
        return echo;
    }

    /// <summary>
    /// The stored treatment <see cref="ITreatmentService.FindSameEventIdAsync"/> names, as
    /// <paramref name="store"/> reads it.
    /// </summary>
    private static async Task<Treatment?> FindSameEventAsync(
        Treatment treatment, ITreatmentStore store, bool upload, CancellationToken cancellationToken) =>
        (await FindSameEventsAsync([treatment], store, upload, cancellationToken)).GetValueOrDefault(treatment);

    private static async Task<Dictionary<Treatment, Treatment>> FindSameEventsAsync(
        IReadOnlyCollection<Treatment> treatments, ITreatmentStore store, bool upload, CancellationToken cancellationToken)
    {
        var matches = new Dictionary<Treatment, Treatment>();
        List<(Treatment Treatment, long[] Times)> sent =
        [
            .. treatments
                .Where(t => t.Mills > 0 && RepresentableInstant.Holds(t.Mills))
                .Select(t => (t, new[] { PreBolusSplit.AsStored(t).Mills, t.Mills }.Distinct().ToArray())),
        ];

        if (upload)
        {
            var uploads = await StoredAtAsync(store.GetUploadsAtAsync);
            Match((treatment, at) => TreatmentFallbackKey.OfTheApp(treatment, uploads[at]));
            sent.RemoveAll(t => matches.ContainsKey(t.Treatment) || !t.Times.Any(uploads.Contains));
        }

        var served = await StoredAtAsync(store.GetAtAsync);
        Match((_, at) => served[at]);
        return matches;

        async Task<ILookup<long, Treatment>> StoredAtAsync(
            Func<IReadOnlyCollection<long>, CancellationToken, Task<IReadOnlyList<Treatment>>> read) =>
            (sent.Count == 0 ? [] : await read([.. sent.SelectMany(t => t.Times).Distinct()], cancellationToken))
            .ToLookup(t => t.Mills);

        void Match(Func<Treatment, long, IEnumerable<Treatment>> storedAt)
        {
            foreach (var (treatment, times) in sent)
            {
                List<Treatment> stored = [.. times.SelectMany(at => storedAt(treatment, at)).Where(t => !string.IsNullOrEmpty(t.Id))];
                if (SameEventAmong(treatment, stored) is { } match)
                    matches[treatment] = match;
            }
        }
    }

    /// <summary>The treatment of <paramref name="stored"/> that <paramref name="treatment"/> is a re-send of by its <see cref="TreatmentFallbackKey"/>.</summary>
    internal static Treatment? SameEventAmong(Treatment treatment, IReadOnlyCollection<Treatment> stored)
    {
        stored = [.. stored.Where(t => EffectiveProfileSwitch.AreAlike(treatment, t))];
        // NIGHTSCOUT-COMPAT: when no record matches the meal as it is stored, it is matched as sent,
        // with its carbs at its own time, as a meal stored whole (by the socket's dbAdd, or before the
        // split) still holds them. Nightscout keeps the re-send beside it, which counts the carbs
        // twice. The carbs split off another meal are not a meal stored whole.
        var asStored = PreBolusSplit.AsStored(treatment);
        return stored.FirstOrDefault(t => TreatmentFallbackKey.Matches(asStored, t, withAmounts: true))
            ?? stored.FirstOrDefault(t => t.PreBolusMealId is null && TreatmentFallbackKey.Matches(treatment, t, withAmounts: true));
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsModifiedSinceAsync(
        long lastModifiedMills, int limit = 500, CancellationToken cancellationToken = default)
    {
        return await _store.GetModifiedSinceAsync(lastModifiedMills, limit, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BulkWrite<Treatment>> CreateTreatmentsAsync(
        IEnumerable<Treatment> treatments, WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default) =>
        CreateAsync(treatments, splitPreBolus: false, origin, TreatmentWriteMode.Upload, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// As <see cref="CreateTreatmentsAsync"/>, with each treatment sent by its <c>syncIdentifier</c> alone written over the
    /// one it re-sends (<see cref="ITreatmentDecomposer.SettleSyncIdentifiersAsync"/>), and each meal split by
    /// <see cref="PreBolusSplit"/>.
    /// </remarks>
    public Task<BulkWrite<Treatment>> CreateV1TreatmentsAsync(
        IEnumerable<Treatment> treatments, WriteOrigin origin = WriteOrigin.Live, bool upload = true,
        CancellationToken cancellationToken = default) =>
        CreateAsync(
            treatments, splitPreBolus: true, origin, upload ? TreatmentWriteMode.Upload : TreatmentWriteMode.Edit,
            cancellationToken);

    /// <inheritdoc />
    public async Task<DecompositionResult> ImportTreatmentsAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default)
    {
        _processing.PurifyDocuments(treatments);
        (var dated, var refused) = TreatmentRefusal.SplitByTime(_logger, treatments);
        await RecordRejectedAsync(refused);

        var result = await _decomposer.DecomposeBatchAsync(dated, WriteOrigin.Backfill, cancellationToken);
        result.RefusedAlone += refused.Count + result.Rejected.Count;
        return result;
    }

    /// <inheritdoc />
    public Task<long> CountTreatmentsAsync(string? find = null, CancellationToken cancellationToken = default) =>
        _store.CountAsync(find, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredIdsFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        _decomposer.GetLegacyIdsFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.GetKeptDosesAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpansFromSourceAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default) =>
        _decomposer.GetOpenSpansFromSourceAsync(source, after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpansFromSourceAsync(
        string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit,
        CancellationToken cancellationToken = default) =>
        _decomposer.GetClosedSpansFromSourceAsync(source, from, before, after, limit, cancellationToken);

    /// <inheritdoc />
    public async Task<int> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
    {
        using var telling = _telling?.ByTheWriter();
        var began = BeginAnnouncedWrite();
        try
        {
            return await _decomposer.DeleteFromSourceAsync(source, legacyIds, cancellationToken);
        }
        finally
        {
            // The delete can fail after its commit, and the next pull finds nothing left to delete.
            var copies = WrittenCopies();
            await _told.TellWriteAsync(ToldChanges.None, [], copies, began);
            await SendWrittenByConnectorAsync(copies);
        }
    }

    /// <inheritdoc />
    public Task<T> DeletingByConnectorAsync<T>(Func<Task<T>> delete) => SendingWrittenByConnectorAsync(delete);

    /// <inheritdoc />
    public Task<T> WritingByConnectorAsync<T>(Func<Task<T>> change) => SendingWrittenByConnectorAsync(change);

    private async Task<T> SendingWrittenByConnectorAsync<T>(Func<Task<T>> write)
    {
        BeginAnnouncedWrite();
        if (_hiddenCopies is not null)
            _hiddenCopies.KeepsActivities = _meals is not null && !NightscoutPull.IsUnderWay;
        try
        {
            return await write();
        }
        finally
        {
            if (_hiddenCopies is not null)
                _hiddenCopies.KeepsActivities = false;
            await SendWrittenByConnectorAsync(WrittenCopies());
        }
    }

    /// <inheritdoc />
    public Task SendActivitiesDeletedByConnectorAsync(IReadOnlyCollection<RowOfDelete> deleted) =>
        _meals is null || NightscoutPull.IsUnderWay ? Task.CompletedTask : _meals.SendActivitiesByConnectorAsync([], deleted);

    /// <summary>
    /// Sends what <paramref name="written"/> deleted, then the spans it changed: up to 15.0.6 a span sent first could
    /// take the document of a deleted one of the same time and event type.
    /// </summary>
    private async Task SendWrittenByConnectorAsync(LinkedCopies? written)
    {
        if (written is null)
            return;

        await SendDeletedByConnectorAsync(written.DeletedRows);
        if (_meals is null || NightscoutPull.IsUnderWay)
            return;

        await _meals.SendSpansChangedByConnectorAsync(written.ChangedSpans);
        await _meals.SendActivitiesByConnectorAsync(written.Activities, written.DeletedActivities);
    }

    /// <inheritdoc />
    public Task SendDeletedByConnectorAsync(IReadOnlyCollection<IV4Record> deleted) =>
        SendDeletedByConnectorAsync([.. deleted.Select(V4TreatmentChanges.RowOf).OfType<V4TreatmentChanges.Row>()]);

    /// <summary>
    /// Takes the documents of the records a connector deleted out of Nightscout
    /// (<see cref="V4TreatmentChanges.SendDeletedByConnectorAsync"/>), unless it is the Nightscout connector: its source
    /// took the records back itself.
    /// </summary>
    private Task SendDeletedByConnectorAsync(IReadOnlyCollection<V4TreatmentChanges.Row> deleted) =>
        _meals is null || deleted.Count == 0 || NightscoutPull.IsUnderWay
            ? Task.CompletedTask
            : _meals.SendDeletedByConnectorAsync([.. deleted.Where(row => !DataSources.IsNightscoutConnector(row.DataSource))]);

    private async Task<T> AnnouncingAsync<T>(
        Func<Task<IReadOnlyList<StoredTreatmentRow>>> rows, Func<Task<T>> write, CancellationToken ct, Guid? joins = null) =>
        _rowChanges is null ? await write() : await _rowChanges.AnnounceAsync(async () => await rows(), write, ct, joins);

    /// <inheritdoc />
    public Task<T> AnnouncingRowsAsync<T>(
        Type recordType, Func<Task<IReadOnlyCollection<Guid>>> ids, Func<Task<T>> write, Guid? joins = null,
        CancellationToken cancellationToken = default) =>
        LegacyTreatmentTables.Models.Contains(recordType)
            ? AnnouncingAsync(
                async () => [.. (await ids()).Select(id => new StoredTreatmentRow(recordType, id))], write, cancellationToken, joins)
            : write();

    /// <inheritdoc />
    public Task<T> AnnouncingFoodsAsync<T>(
        Func<Task<IReadOnlyCollection<Guid>>> carbIntakeIds, Func<Task<T>> write, CancellationToken cancellationToken = default) =>
        _rowChanges is null ? write() : _rowChanges.AnnounceFoodsAsync(carbIntakeIds, write, _meals, cancellationToken);

    /// <inheritdoc />
    public async Task<T> AnnouncingPurgeAsync<T>(
        DateTime now, Func<DateTime, DateTime, Task<ILookup<Type, Guid>>> current, Func<Task<T>> purge, Func<T, long> deleted,
        CancellationToken cancellationToken = default)
    {
        // A purge that fails has deleted what its earlier tables held, however many that was.
        long count = 0;
        var failed = true;
        try
        {
            var result = await AnnouncingAsync(async () => await PurgedRowsAsync(), purge, cancellationToken);
            count = deleted(result);
            failed = false;
            return result;
        }
        finally
        {
            if (failed || count > 0)
                await _events.OnBulkDeletedAsync(count, CancellationToken.None);
        }

        async Task<IReadOnlyList<StoredTreatmentRow>> PurgedRowsAsync()
        {
            var rows = (await current(now - CurrentTreatments.Window, now))
                .SelectMany(ofModel => ofModel.Select(id => new StoredTreatmentRow(ofModel.Key, id))).ToList();
            foreach (var (eventType, within) in CurrentTreatments.LatestOf)
            {
                if (await _store.GetLatestOfTypeAsync(eventType, (now - within).ToMills(), now.ToMills(), cancellationToken) is { RecordId: { } latest })
                    rows.Add(new StoredTreatmentRow(
                        eventType == TreatmentTypes.ProfileSwitch ? typeof(ProfileActivation) : typeof(Core.Models.V4.DeviceEvent), latest));
            }

            return rows;
        }
    }

    /// <inheritdoc />
    public Task<int> RekeyClientIdRecordsAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.RekeyClientIdRecordsAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<Treatment>> ResolveStoredIdentitiesAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.ResolveStoredIdentitiesAsync(treatments, cancellationToken);

    /// <inheritdoc />
    public Task<TreatmentRepublish> SelectForRepublishAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.SelectForRepublishAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public async Task<int> RepublishSpansAsync(
        string source, IReadOnlyList<Treatment> treatments, WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _processing.PurifyDocuments(treatments);
        using var telling = origin == WriteOrigin.Live ? _telling?.ByTheWriter() : null;
        var began = BeginAnnouncedWrite();
        var written = await _decomposer.RepublishSpansAsync(source, treatments, origin, cancellationToken);
        if (origin == WriteOrigin.Live)
            await AnnounceCreatedAsync([.. written.Select(t =>
                new StoredTreatment.Unnamed(t) { Updated = true, Source = source })], began);

        return written.Count;
    }

    private async Task<BulkWrite<Treatment>> CreateAsync(
        IEnumerable<Treatment> treatments, bool splitPreBolus, WriteOrigin origin, TreatmentWriteMode mode,
        CancellationToken cancellationToken)
    {
        var treatmentList = treatments.ToList();
        _processing.PurifyDocuments(treatmentList);

        IReadOnlyDictionary<Treatment, IReadOnlyList<string?>>? resent = null;
        var clamped = _services?.GetService<ICategoryReadContext>() is { IsHistoryClamped: true };
        if (splitPreBolus)
        {
            var settled = await _decomposer.SettleSyncIdentifiersAsync(treatmentList, clamped, cancellationToken);
            resent = clamped ? settled : null;
            treatmentList = await SplitPreBolusAsync(treatmentList, cancellationToken);
        }

        // After the split, whose halves the write counts; a meal with such a time is not split.
        (treatmentList, var refused) = TreatmentRefusal.SplitByTime(_logger, treatmentList);
        await RecordRejectedAsync(refused);

        var stored = new List<StoredTreatment>();
        using var telling = origin == WriteOrigin.Live ? _telling?.ByTheWriter() : null;
        var began = BeginAnnouncedWrite();
        try
        {
            var created = origin == WriteOrigin.Live || _telling is null ? await StoreAsync() : await _telling.TogetherAsync(StoreAsync);
            await RecordRejectedAsync(created);
            return refused.Count == 0 ? created : WithRefused(created, refused);
        }
        catch (TreatmentBatchFailedException failed)
        {
            await RecordRejectedAsync(failed.Written);
            if (failed.InnerException is OperationCanceledException canceled && cancellationToken.IsCancellationRequested)
                ExceptionDispatchInfo.Throw(canceled);
            throw;
        }
        finally
        {
            // Announce what committed, whatever ended the batch.
            if (origin == WriteOrigin.Live)
                await AnnounceCreatedAsync(stored, began, WrittenCopies());

            // Write-back sends the announced treatment as a whole document, so it takes the kept ids first.
            foreach (var (treatment, sent) in resent ?? new Dictionary<Treatment, IReadOnlyList<string?>>())
                TreatmentClientId.DropKept(treatment, sent);
        }

        async Task<BulkWrite<Treatment>> StoreAsync() =>
            treatmentList.Count == 0 && refused.Count > 0
                ? new BulkWrite<Treatment>([], 0)
                : await _store.CreateAsync(treatmentList, origin, cancellationToken, stored, mode);
    }

    /// <summary><paramref name="written"/>, whose positions count the treatments left, with those <paramref name="refused"/> before the write.</summary>
    private static BulkWrite<Treatment> WithRefused(
        BulkWrite<Treatment> written, IReadOnlyList<BulkWriteRejection<Treatment>> refused) =>
        new(written, written.SkippedDeleted)
        {
            Updated = written.Updated,
            Unchanged = written.Unchanged,
            HeldByAnother = written.HeldByAnother,
            Invalidated = written.Invalidated,
            SpansKept = written.SpansKept,
            Rejected = refused.WithLater(written.Rejected),
            StoredInPart = [.. refused.WithLater(written.StoredInPart).Except(refused)],
        };

    /// <summary>
    /// Announces stored treatments as reads serve them, for the reason <see cref="PatchTreatmentAsync"/>
    /// reads its record back: a create returns the id of the record it wrote, and a carb intake paired
    /// into a meal is served under its bolus's. Treatments served as one are announced once. One that
    /// updated a stored record (<see cref="StoredTreatment.Updated"/>) is announced as the update it
    /// is, so write-back looks for the copy upstream holds before writing, as for any edit: sent as a
    /// create, unlooked-for, it would store a second copy beside one held under another form. A live
    /// treatment the create deleted (<see cref="StoredTreatment.Deleted"/>) is announced as a delete to write-back;
    /// a client is told what the delete changed of the treatments reads serve (<see cref="ServedTreatmentEvents.TellWriteAsync"/>).
    /// </summary>
    /// <param name="stored">What the create stored.</param>
    /// <param name="began"><see cref="BeginAnnouncedWrite"/> of the create.</param>
    /// <param name="linked">
    /// The records it linked as copies. Write-back is told of a hidden copy as of any other treatment;
    /// a client is told only of what they changed of the treatments reads serve (<see cref="ServedChangesAsync"/>).
    /// </param>
    private async Task AnnounceCreatedAsync(IReadOnlyList<StoredTreatment> stored, long began, LinkedCopies? linked = null)
    {
        List<Treatment> deleted = [.. stored.OfType<StoredTreatment.Deleted>().Select(d => d.Created)];
        var takenBack = stored.OfType<StoredTreatment.Deleted>().Select(d => LegacyIdCase.Stored(d.Key)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        stored = [.. stored.Where(s => s is not StoredTreatment.Deleted)];
        if (stored.Count == 0)
        {
            await _told.TellWriteAsync(ToldChanges.None, deleted, linked, began);
            foreach (var treatment in deleted)
                await _events.OnDeletedAsync(treatment, CancellationToken.None);
            await SendTakenBackAsync(linked, row => row.LegacyId is { } id && takenBack.Contains(id));
            return;
        }

        (stored, var readBack) = WithoutUnreadBeside(stored, await ReadBackAsync(stored));
        var unread = new List<StoredTreatment>();
        var served = new List<Treatment>(stored.Count);
        var upstream = new List<Treatment>(stored.Count);
        var updated = new HashSet<Treatment>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < stored.Count; i++)
        {
            var created = stored[i].Created;
            if (readBack is not null && readBack.Served[i] is null)
                _logger.LogWarning("Created treatment {Id} did not read back", created.Id);

            var read = readBack?.Served[i];
            if (read is null)
                unread.Add(stored[i]);
            var announced = read ?? UnderHeldId(stored[i], NamingItsRecord(stored[i]));
            // A state span reads back with no data source, and a treatment not read back has the upload's.
            announced.DataSource = read?.DataSource ?? stored[i].Source;
            served.Add(announced);
            // Upstream holds one document for both.
            if (stored[i].IsBeside)
                continue;
            var sent = readBack?.WithoutCarbsApart.GetValueOrDefault(i) ?? announced;
            if (read is not null && stored[i].HasBeside && await ReadSplitUploadAsync(stored[i].LegacyId, created.Id) is { } split)
                sent = split.Upstream ?? split.Served.FirstOrDefault() ?? sent;
            sent.DataSource ??= announced.DataSource;
            upstream.Add(sent);
            if (stored[i].Updated)
                updated.Add(sent);
        }

        var unshown = linked is null
            ? []
            : stored.Where((s, i) => s.NamedBy is { } row
                    && (!IsShownBy(row, readBack?.Served[i]) || readBack?.BesideCopies.Contains(row.Id) == true))
                .Select(s => s.NamedBy!.Value).ToHashSet();
        var besideStored = stored
            .Where(s => s.InsertedRows.Count > 0 && s.Records.Any(record => !s.InsertedRows.Contains(record.Id)))
            .SelectMany(s => s.InsertedRows).ToHashSet();
        var distinct = upstream.DistinctBy(t => t.Id).ToList();
        List<Treatment> inserted = [.. distinct.Where(t => !updated.Contains(t))];
        List<Treatment> reuploads = [.. distinct.Where(updated.Contains)];
        IReadOnlyList<ServedChange> written = [.. served.Select((t, i) => new ServedChange(t, !stored[i].Updated))];
        var told = linked is null || (linked.Hidden.Count == 0 && linked.Joined.Count == 0 && unshown.Count == 0)
            ? new ToldChanges([.. written.DistinctBy(change => change.Served.Id)])
            : await ServedChangesAsync(stored, written, linked, unshown);
        var reshaped = await _told.TellWriteAsync(
            told, deleted, linked, began, besideStored, stored.SelectMany(s => s.InsertedRows.Concat(s.UpdatedRows)));

        foreach (var treatment in deleted)
            await _events.OnDeletedAsync(treatment, CancellationToken.None);
        // Before the creates: up to 15.0.6 Nightscout refuses a dose at the time and of the type of one it holds.
        await SendTakenBackAsync(linked, row => row.LegacyId is { } id && takenBack.Contains(id));

        var doseTookCarbs = stored.Any(s => s.Records.Any(r => r is Core.Models.V4.Bolus && s.InsertedRows.Contains(r.Id))
            && s.Records.Any(r => r is Core.Models.V4.CarbIntake && !s.InsertedRows.Contains(r.Id)));
        var withCarbs = stored.Where(s => s.Records.Any(r => r is Core.Models.V4.CarbIntake))
            .SelectMany(s => s.Records.OfType<Core.Models.V4.Bolus>()).Select(bolus => bolus.Id).ToHashSet();
        var apart = await SendMealsApartAsync(
            distinct, linked, byRow: t => LacksItsCarbs(t) && (doseTookCarbs || (t.RecordId is { } bolus && withCarbs.Contains(bolus))));
        inserted.RemoveAll(apart.Contains);
        var groups = GroupsByRow(told);
        foreach (var treatment in unread)
        {
            if (treatment.NamedBy is { } row)
                groups[row.Id] = [.. groups.GetValueOrDefault(row.Id) ?? [], .. treatment.InsertedRows, .. treatment.UpdatedRows];
        }

        await SendCreatedUpstreamAsync(inserted, linked, groups, began);
        foreach (var reupload in reuploads.Where(t => !apart.Contains(t)))
            await SendUpdatedUpstreamAsync(reupload, linked, [], groups, began);
        if (doseTookCarbs)
            await SendMealsLeftUpstreamAsync(reshaped, linked, distinct.Select(t => t.Id).ToHashSet(), began);
        await SendLeftOutAsync(stored.Where(s => s.InsertedRows.Count > 0).Select(s => s.LegacyId));
    }

    /// <summary>
    /// <paramref name="stored"/> with what <paramref name="readBack"/> serves of it, without each treatment beside another
    /// (<see cref="StoredTreatment.IsBeside"/>) that did not read back, and each dose beside a treatment that did not and is
    /// then told of as it was sent, dose included.
    /// </summary>
    private static (IReadOnlyList<StoredTreatment> Stored, TreatmentReadBack? ReadBack) WithoutUnreadBeside(
        IReadOnlyList<StoredTreatment> stored, TreatmentReadBack? readBack)
    {
        List<int> told = [.. Enumerable.Range(0, stored.Count)
            .Where(i => !stored[i].IsBeside
                || (readBack?.Served[i] is not null && (readBack.Served[i - 1] is not null || !HoldsDoseOf(stored[i - 1].Created, stored[i]))))];
        if (told.Count == stored.Count)
            return (stored, readBack);

        return ([.. told.Select(i => stored[i])], readBack is null ? null : readBack with
        {
            Served = [.. told.Select(i => readBack.Served[i])],
            WithoutCarbsApart = told.Index().Where(t => readBack.WithoutCarbsApart.ContainsKey(t.Item))
                .ToDictionary(t => t.Index, t => readBack.WithoutCarbsApart[t.Item]),
        });

        // A temp basal is told of as its row holds it, without the dose.
        static bool HoldsDoseOf(Treatment sent, StoredTreatment beside) =>
            sent is { Insulin: not null } or { Carbs: not null }
            && beside.NamedBy is { } row && (row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake));
    }

    /// <summary>
    /// The treatment as the create returned it, with the identity a read would have given it: without its row and its
    /// legacy id, an overlapping delete is not found and its copy upstream can never be removed.
    /// </summary>
    private static Treatment NamingItsRecord(StoredTreatment stored)
    {
        var created = stored.Created;
        created.LegacyId ??= stored.LegacyId;
        if (stored.NamedBy is { } row)
        {
            created.RecordId ??= row.Id;
            if (row.Model == typeof(Bolus))
                created.CarbsRecordId ??= stored.Records.OfType<CarbIntake>().FirstOrDefault()?.Id;
        }

        return created;
    }

    /// <summary>
    /// Sends created treatments upstream in one batch, but for those another write changed since: they go one by one, as
    /// reads serve them now, and each of the batch follows once a write changed it during the send
    /// (<see cref="SendUpdatedUpstreamAsync"/>).
    /// </summary>
    private async Task SendCreatedUpstreamAsync(
        IReadOnlyList<Treatment> inserted, LinkedCopies? copies, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups, long began)
    {
        var since = began;
        var moved = _overlapping?.TakeMoved([.. inserted.SelectMany(t => RowsAndCopiesOf(t, groups))], ref since) ?? [];
        var overtaken = inserted.Where(t => RowsAndCopiesOf(t, groups).Any(moved.Contains)).ToList();
        List<Treatment> batch = [.. inserted.Except(overtaken)];
        if (batch.Count > 0)
            await _events.OnCreatedAsync(batch, CancellationToken.None);
        foreach (var treatment in batch)
            await SendUpdatedUpstreamAsync(treatment, copies, [], groups, since, sent: true);
        foreach (var treatment in overtaken)
            await SendUpdatedUpstreamAsync(treatment, copies, [], groups, began);
    }

    private static IEnumerable<Guid> RowsOf(Treatment treatment) =>
        new[] { treatment.RecordId, treatment.CarbsRecordId }.OfType<Guid>();

    /// <summary>The rows of <paramref name="treatment"/> and of the groups they are in.</summary>
    private static IReadOnlyCollection<Guid> RowsAndCopiesOf(
        Treatment treatment, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups) =>
        [.. RowsOf(treatment).SelectMany(row => groups.TryGetValue(row, out var group) ? group.Append(row) : [row]).Distinct()];

    /// <summary>The duplicate group of each row that is in one of <paramref name="told"/>'s.</summary>
    private static Dictionary<Guid, IReadOnlyList<Guid>> GroupsByRow(ToldChanges told) =>
        told.Groups
            .SelectMany(group => group.Select(row => (Row: row, Group: group)))
            .DistinctBy(member => member.Row)
            .ToDictionary(member => member.Row, member => member.Group);

    /// <summary>
    /// Sends upstream the meals of <paramref name="written"/> that are not one document there
    /// (<see cref="Treatment.JoinsRecords"/>), what an edit or a delete left of one when it took out a half, and those
    /// <paramref name="byRow"/> picks, of whose document the treatment alone does not tell. What a connector stores is
    /// sent as it is announced.
    /// </summary>
    /// <returns>Those meals, which no sink is to send again.</returns>
    private async Task<HashSet<Treatment>> SendMealsApartAsync(
        IReadOnlyList<Treatment> written, LinkedCopies? copies, IReadOnlyList<V4TreatmentChanges.Row>? gone = null,
        Func<Treatment, bool>? byRow = null)
    {
        var apart = new HashSet<Treatment>(ReferenceEqualityComparer.Instance);
        if (_meals is null || copies is null || IsFromASource)
            return apart;

        apart.UnionWith(written.Where(t => t.RecordId is not null && (t.JoinsRecords || gone is { Count: > 0 } || byRow?.Invoke(t) == true)));
        if (apart.Count > 0)
            await _meals.SendMealsAsync(apart, copies, gone ?? []);
        return apart;
    }

    /// <summary>Whether a connector writes, whose source knows of what it sent.</summary>
    private static bool IsFromASource => NightscoutPull.IsUnderWay || UpstreamFingerprintScope.IsConnectorPublish;

    /// <summary>
    /// Takes back upstream the records <paramref name="copies"/> deleted that <paramref name="isTakenBack"/> picks, those
    /// an app sent with <c>isValid: false</c>, with what went with them (<see cref="V4TreatmentChanges.SendTakenBackAsync"/>).
    /// </summary>
    private async Task SendTakenBackAsync(LinkedCopies? copies, Func<V4TreatmentChanges.Row, bool> isTakenBack)
    {
        if (_meals is null || copies is null || NightscoutPull.IsUnderWay)
            return;

        var rows = copies.DeletedRows.Where(isTakenBack).ToList();
        if (rows.Count == 0)
            return;

        var groups = rows.Select(row => row.CorrelationId).OfType<Guid>().ToHashSet();
        // With the carbs a v1 write split off the meal, which are a treatment of their own.
        var keys = rows.SelectMany(row => PreBolusSplit.CarbsIdLookupForms(row.Key).Append(row.Key)).ToHashSet(StringComparer.Ordinal);
        await _meals.SendTakenBackAsync(
            [.. copies.DeletedRows.Where(row => keys.Contains(row.Key) || (row.CorrelationId is { } group && groups.Contains(group)))]);
    }

    /// <summary>
    /// Whether <paramref name="dose"/>, a bolus stored with carbs that were there, is served without them: they stay in
    /// another meal, and may be in the document of their id, which is the bolus's too.
    /// </summary>
    private static bool LacksItsCarbs(Treatment dose) => dose is { Insulin: not null, Carbs: null };

    /// <summary>The halves an edit or a delete took out of the meal it left as <paramref name="written"/>, where they had, or may have had, a document of their own.</summary>
    private static List<V4TreatmentChanges.Row> TakenOutOf(Treatment written, LinkedCopies? copies) =>
    [
        .. DeletedHalves(copies).Where(half => half.Key != (written.LegacyId ?? written.RecordId?.ToString())
            || V4TreatmentChanges.IsOfAConnector(half.DataSource) || V4TreatmentChanges.IsOfAConnector(written.DataSource)),
    ];

    private static IEnumerable<V4TreatmentChanges.Row> DeletedHalves(LinkedCopies? copies) =>
        (copies?.DeletedRows ?? []).Where(half => HiddenTreatmentCopies.IsDose(half.Record) && !copies!.DeletedCopies.Contains(half.Id));

    /// <summary>Forgets what earlier writes of the scope did, so <see cref="WrittenCopies"/> answers for the write that follows.</summary>
    /// <returns><see cref="OverlappingWrites.Begin"/>.</returns>
    private long BeginAnnouncedWrite()
    {
        _hiddenCopies?.Take();
        return _overlapping?.Begin() ?? 0;
    }

    /// <summary>What the writes since <see cref="BeginAnnouncedWrite"/> did, or <c>null</c> when nothing keeps it.</summary>
    private LinkedCopies? WrittenCopies() => _hiddenCopies?.Take();

    /// <summary>
    /// Whether <paramref name="read"/>, the read-back of a treatment <paramref name="row"/> names, shows that row or
    /// the meal it is half of. A row whose id its duplicate group is served under is named by a read that shows another.
    /// </summary>
    private static bool IsShownBy(StoredTreatmentRow row, Treatment? read) =>
        read is not null && (read.RecordId is not { } shown || shown == row.Id || read.Id != row.Id.ToString());

    /// <summary>
    /// What a client is told of a write that linked records as copies or wrote over some, each treatment once:
    /// <paramref name="announced"/>, but for the treatments a record of a duplicate group names, whose changes the
    /// store reads.
    /// </summary>
    /// <remarks>
    /// When no read shows the writer the group a record joined, because the writer's history clamp hides it or the
    /// read failed, the record is not sent, whether it is a hidden copy or took the group over: clients hold the
    /// group already, and sent under its own id the record would count as a second dose. Nor is one sent whose group
    /// clients hold under another id (<see cref="ServedCopies.Untold"/>). The records written beside it that joined
    /// none are sent as the write left them.
    /// </remarks>
    private async Task<ToldChanges> ServedChangesAsync(
        IReadOnlyList<StoredTreatment> stored, IReadOnlyList<ServedChange> announced, LinkedCopies linked,
        IReadOnlySet<StoredTreatmentRow> unshown)
    {
        var insertedRows = stored.SelectMany(s => s.InsertedRows).ToHashSet();
        var updatedRows = stored.SelectMany(s => s.UpdatedRows).ToHashSet();
        var hiddenRows = linked.Hidden.SelectMany(ids => ids).ToHashSet();
        var joinedRows = linked.Joined.SelectMany(ids => ids).ToHashSet();
        var readFailed = false;
        ServedCopies copies;
        try
        {
            copies = await _store.ReadServedCopiesAsync(
                new CopyWrite(
                    linked, insertedRows, updatedRows, unshown.ToLookup(row => row.Model, row => row.Id)),
                CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(
                ex, "The duplicate groups of {Count} treatment records could not be read",
                hiddenRows.Union(joinedRows).Union(unshown.Select(row => row.Id)).Count());
            copies = new ServedCopies(new HashSet<Guid>(), [], joinedRows);
            readFailed = true;
        }

        foreach (var change in copies.Changes)
            change.Served.DataSource ??= stored.FirstOrDefault(s => s.NamedBy is { } row && row.Id == change.Served.RecordId)?.Source;

        return new ToldChanges(
        [
            .. announced
                .SelectMany((change, i) => Told(stored[i], change))
                .Concat(copies.Changes)
                .GroupBy(change => change.Served.Id)
                .Select(same => new ServedChange(same.First().Served, same.Any(change => change.Created))),
        ])
        {
            Groups = copies.Groups,
            Untold = copies.Untold,
            Removed = copies.Removed,
        };

        IEnumerable<ServedChange> Told(StoredTreatment treatment, ServedChange change)
        {
            if (treatment.NamedBy is not { } row)
                return [change];
            if (copies.Records.Contains(row.Id))
                return [];
            var partHidden = hiddenRows.Contains(row.Id)
                || (unshown.Contains(row) && treatment.Records.Any(record => hiddenRows.Contains(record.Id)));
            if (!partHidden && readFailed && IsHeld(treatment, row, change))
                return [change with { Created = false }];
            if (!partHidden && !copies.Untold.Contains(row.Id)
                && !(IsMealHalf(row) && treatment.Records.Any(record => copies.Untold.Contains(record.Id))))
                return [change];
            return LegacyTreatmentTables
                .AssembleWritten(
                [
                    .. treatment.Records.Where(r =>
                        !hiddenRows.Contains(r.Id) && !copies.Untold.Contains(r.Id) && !copies.Records.Contains(r.Id)),
                ])
                .Select(served => new ServedChange(served, served.RecordId is { } id && insertedRows.Contains(id)));
        }

        static bool IsMealHalf(StoredTreatmentRow row) => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake);

        // A row that joined a stored group is served under the id of the copy clients hold.
        bool IsHeld(StoredTreatment treatment, StoredTreatmentRow row, ServedChange change) =>
            treatment is StoredTreatment.Named
            && (row.Model == typeof(StateSpan)
                ? joinedRows.Contains(row.Id)
                : Guid.TryParse(change.Served.Id, out var held) && held != row.Id && !insertedRows.Contains(held));
    }

    /// <summary>What the create answered, under the id reads serve it by when that is another than its app was given.</summary>
    private static Treatment UnderHeldId(StoredTreatment stored, Treatment created) =>
        stored is StoredTreatment.Named { ServedId: { } held } ? ServedTreatmentEvents.Under(created, held) : created;

    /// <returns><c>null</c> when the read failed.</returns>
    /// <remarks>The write has committed, so a failed read-back announces the treatments as written.</remarks>
    private async Task<TreatmentReadBack?> ReadBackAsync(IReadOnlyList<StoredTreatment> stored)
    {
        try
        {
            return await _store.ReadBackAsync(stored, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "{Count} created treatments could not be read back", stored.Count);
            return null;
        }
    }

    /// <summary>
    /// <see cref="PreBolusSplit"/> over a batch. A meal whose id the user deleted keeps its carbs
    /// deleted too: its bolus is refused under that id, and its carbs would otherwise be written
    /// fresh under their own. The meals it splits have their ids settled first, as the carbs take an
    /// id derived from the meal's.
    /// </summary>
    private async Task<List<Treatment>> SplitPreBolusAsync(List<Treatment> treatments, CancellationToken ct)
    {
        await _decomposer.SettleIdentitiesAsync([.. treatments.Where(PreBolusSplit.Applies)], ct);
        var meals = treatments.Select(t => PreBolusSplit.Split(t, TreatmentDecomposer.NormalizeIdentity)).ToList();
        var split = meals.Where(halves => halves.Count == 2).Select(halves => halves[0].Id!).ToList();
        if (split.Count == 0)
            return [.. meals.SelectMany(halves => halves)];

        await _decomposer.SettleSplitCarbsIdsAsync([.. meals.Where(halves => halves.Count == 2).Select(halves => halves[1])], ct);

        var deleted = await _decomposer.GetDeletedByUserAsync(split, ct);
        return [.. meals.SelectMany(halves =>
            halves.Count == 2 && deleted.Contains(halves[0].Id!) ? halves.Take(1) : halves)];
    }

    /// <summary>
    /// Keeps an update the store refused for its data as a rejected upload, as a create's refusal
    /// is kept, and returns what tells the caller it was refused.
    /// </summary>
    private async Task<TreatmentRefusedException> RefuseAsync(Treatment treatment, Exception ex)
    {
        var rejection = TreatmentRefusal.Reject(_logger, 0, treatment, ex);
        await RecordRejectedAsync([rejection]);
        return new TreatmentRefusedException(rejection.Reason, ex);
    }

    /// <summary>
    /// Runs an edit and answers a refusal of its data (<see cref="RefuseAsync"/>) for the treatment
    /// <paramref name="attempted"/> names once the edit has built it; a refusal before that is rethrown.
    /// </summary>
    private async Task<T> RefusingAsync<T>(Func<Treatment?> attempted, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (DbUpdateException ex) when (StoreRefusal.ReasonFor(ex) is not null && attempted() is { } treatment)
        {
            throw await RefuseAsync(treatment, ex);
        }
        catch (TreatmentMappingException ex) when (attempted() is { } treatment)
        {
            throw await RefuseAsync(treatment, ex);
        }
    }

    /// <summary>
    /// What to show the owner of treatments stored <paramref name="inPart"/> and of those whose span was left out for the
    /// one stored under their id, whose uploader is answered as if they were stored. The rejected uploads hold one reason
    /// for an id, so a treatment that is both has them in one.
    /// </summary>
    private static IReadOnlyList<BulkWriteRejection<Treatment>> LeftOut(
        IReadOnlyList<BulkWriteRejection<Treatment>> inPart, IReadOnlyList<KeptSpan<Treatment>> kept)
    {
        var both = inPart.Where(r => r.Change is null && r.Record.Id is { Length: > 0 }).ToLookup(r => r.Record.Id);
        var joined = kept.Where(k => both.Contains(k.Record.Id)).Select(k => k.Record.Id).ToHashSet();
        return
        [
            .. inPart.Where(r => r.Change is not null || !joined.Contains(r.Record.Id)),
            .. kept.Select(k => new BulkWriteRejection<Treatment>(
                k.Position, k.Record,
                string.Join(" ", [StateSpanWriteScopeGuard.KeptReason(k.Stored), .. both[k.Record.Id].Select(r => r.Reason)]))),
        ];
    }

    /// <summary>A copy of <paramref name="treatment"/> that a write over a stored one, which takes ids it holds, does not change.</summary>
    private static Treatment AsSent(Treatment treatment)
    {
        var sent = treatment.ShallowCopy();
        sent.AdditionalProperties = treatment.AdditionalProperties is { } extra ? new(extra) : null;
        return sent;
    }

    private Task RecordRejectedAsync(BulkWrite<Treatment> written) =>
        RecordRejectedAsync([.. written.Rejected, .. LeftOut(written.StoredInPart, written.SpansKept)]);

    private Task RecordRejectedAsync(IReadOnlyList<BulkWriteRejection<Treatment>> refused) =>
        _rejected is not null && refused.Count > 0
            ? _rejected.RecordTreatmentsAsync(refused, CancellationToken.None)
            : Task.CompletedTask;

    /// <inheritdoc />
    /// <returns>The updated <see cref="Treatment"/>, or <see langword="null"/> if not found.</returns>
    public Task<Treatment?> UpdateTreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, treatment, TreatmentWriteMode.Edit, cancellationToken);

    /// <inheritdoc />
    public Task<Treatment?> ReplaceTreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        ReplaceAsync(id, treatment, splitPreBolus: false, cancellationToken);

    /// <summary>
    /// Writes an upload over the one stored under <paramref name="id"/>. One that reads show another source's copy for is
    /// written as a create of its id: a create announces what a hidden copy changed of the treatments clients hold, and an
    /// edit announces the treatment served under the id, which is not the one written.
    /// </summary>
    private async Task<Treatment?> ReplaceAsync(
        string id, Treatment treatment, bool splitPreBolus, CancellationToken cancellationToken)
    {
        if (!splitPreBolus && await _store.GetUploadAsync(id, cancellationToken) is var stored and not { IsCopy: true })
        {
            var updated = await UpdateAsync(id, treatment, TreatmentWriteMode.Upload, cancellationToken);
            // Clients were told of it under the id its duplicate group is served by; its app holds it under its own.
            if (updated?.RecordId is not { } row || row != stored?.Treatment.RecordId || updated.Id == stored.Treatment.Id)
                return updated;
            var answered = updated.ShallowCopy();
            answered.Id = stored.Treatment.Id;
            return answered;
        }

        return await WriteOverAsync(id, treatment, splitPreBolus, TreatmentWriteMode.Upload, cancellationToken);
    }

    /// <summary>Writes <paramref name="treatment"/> as a create, under the key of the one stored under <paramref name="id"/>.</summary>
    private Task<Treatment?> WriteOverAsync(
        string id, Treatment treatment, bool splitPreBolus, TreatmentWriteMode mode, CancellationToken cancellationToken) =>
        _store.EditAsync(id, async (stored, ct) =>
        {
            var written = await CreateAsync([WrittenOver(treatment, stored, stored.Id)], splitPreBolus, WriteOrigin.Live, mode, ct);
            return !splitPreBolus && written.Rejected is [{ Reason: var reason }]
                ? throw new TreatmentRefusedException(reason)
                : new TreatmentEdit(TreatmentEcho.InSubmittedOrder(written).FirstOrDefault(), written.Rejected.Count == 0);
        }, treatment.IsValid == false ? TreatmentWriteMode.Upload : mode, cancellationToken);

    private async Task<Treatment?> UpdateAsync(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken cancellationToken)
    {
        if (treatment.HasDoseBeside && (treatment.Carbs is not null || treatment.Fat is not null || treatment.Protein is not null))
            treatment.UnreadDoses &= ~UnreadDoses.Carbs;

        if (TreatmentRefusal.SplitByTime(_logger, [treatment]).Refused is [{ } undated])
        {
            await RecordRejectedAsync([undated]);
            throw new TreatmentRefusedException(undated.Reason);
        }

        using var telling = _telling?.ByTheWriter();
        var began = BeginAnnouncedWrite();
        var sent = AsSent(treatment);
        List<StateSpanCategory> kept = [];
        var updated = await RefusingAsync(() => treatment, () => _store.UpdateAsync(id, treatment, mode, cancellationToken, kept));
        if (kept.Count > 0)
        {
            if (string.IsNullOrEmpty(sent.Id))
                sent.Id = id;
            if (updated is null)
                await _told.TellWriteAsync(ToldChanges.None, [], WrittenCopies(), began);
        }
        else if (updated is null)
        {
            return null;
        }

        if (updated is not null)
            await AnnounceEditAsync(updated, treatment.Id, began);

        var answer = kept.Count > 0 ? sent : updated!;

        IReadOnlyList<KeptSpan<Treatment>> keptSpan = kept.Count > 0 ? [new(0, sent, kept[0])] : [];
        var lost = treatment.IsSentAsChange ? UnreadDoseFields.LostOfSent(treatment) : UnreadDoseFields.LeftOut(treatment);
        if (treatment.IsValid == false || lost.Count == 0)
        {
            await RecordRejectedAsync(LeftOut([], keptSpan));
            return answer;
        }

        var inPart = treatment.IsSentAsChange
            ? TreatmentRefusal.ChangedInPart(_logger, treatment, lost)
            : TreatmentRefusal.StoredInPart(_logger, 0, kept.Count > 0 ? sent : treatment);
        await RecordRejectedAsync(LeftOut([inPart], keptSpan));
        return TreatmentEcho.StoredInPart(answer, inPart.Reason);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A treatment <see cref="PreBolusSplit"/> leaves alone takes <see cref="UpdateTreatmentAsync"/>, and
    /// so does one sent with <c>isValid: false</c> that has no carbs to split off, which deletes the stored record it
    /// names rather than writing a meal. One with such carbs is split, so they are deleted with their meal. A meal it splits is written as an edit under the stored record's upsert key, whose bolus half drops any carbs the meal held under that key.
    /// A PUT is an edit by id: it claims no stored part.
    /// NIGHTSCOUT-COMPAT: Nightscout's PUT stores the document as sent; a v1 PUT is split as the POST
    /// is, so a re-send cannot double the meal's carbs.
    /// </remarks>
    public Task<Treatment?> UpdateV1TreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        WriteV1Async(id, treatment, TreatmentWriteMode.Edit, cancellationToken);

    /// <inheritdoc />
    /// <remarks>As <see cref="UpdateV1TreatmentAsync"/>, except that the write is an upload: it claims as a POST does.</remarks>
    public Task<Treatment?> ReplaceV1TreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        WriteV1Async(id, treatment, TreatmentWriteMode.Upload, cancellationToken);

    /// <summary>
    /// Takes the duration of <paramref name="treatment"/>, sent through v1 over <paramref name="served"/>, before its
    /// milliseconds when those alone are as served: a v1 client edits duration alone and sends back the milliseconds it read
    /// beside it, as the treatment report of Nightscout does. A v3 PUT takes the milliseconds, as Nightscout's does.
    /// </summary>
    private static void SettleLengthOver(Treatment treatment, Treatment served)
    {
        if (treatment is { DurationInMilliseconds: { } exact, DurationIsSent: true }
            && served.DurationInMilliseconds == exact
            && served.DurationOnWire != treatment.DurationOnWire)
            treatment.SettleEditedLength(["duration"]);
    }

    private async Task<Treatment?> WriteV1Async(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken cancellationToken)
    {
        if (treatment is { DurationInMilliseconds: not null, DurationIsSent: true }
            && await (mode == TreatmentWriteMode.Upload
                ? GetUploadedTreatmentAsync(id, cancellationToken)
                : _store.GetToEditAsync(id, cancellationToken)) is { } served)
            SettleLengthOver(treatment, served);

        var split = treatment.IsValid == false ? PreBolusSplit.SplitsOffCarbs(treatment) : PreBolusSplit.Applies(treatment);
        if (mode == TreatmentWriteMode.Upload)
            return await ReplaceAsync(id, treatment, split, cancellationToken);
        return split
            ? await WriteOverAsync(id, treatment, splitPreBolus: true, mode, cancellationToken)
            : await UpdateAsync(id, treatment, mode, cancellationToken);
    }

    /// <inheritdoc />
    public Treatment? Patched(Treatment stored, JsonElement patchData)
    {
        var merged = OwnCopy(stored);
        try
        {
            ApplyJsonPatch(merged, patchData, _processing);
            return merged;
        }
        catch (UnreadablePatchException)
        {
            return null;
        }
    }

    /// <summary>A copy whose unread fields can be changed without changing <paramref name="treatment"/>'s.</summary>
    private static Treatment OwnCopy(Treatment treatment)
    {
        var copy = treatment.ShallowCopy();
        copy.AdditionalProperties = treatment.AdditionalProperties is { } extra ? new(extra) : null;
        return copy;
    }

    /// <inheritdoc />
    /// <returns>The patched <see cref="Treatment"/>, or <see langword="null"/> if not found.</returns>
    public async Task<Treatment?> PatchTreatmentAsync(
        string id, JsonElement patchData, CancellationToken cancellationToken = default)
    {
        try
        {
            return await PatchAsync(id, patchData, cancellationToken);
        }
        catch (UnreadablePatchException)
        {
            await RecordUnreadChangeAsync(id, patchData, JsonSerializerOptions.Default);
            throw;
        }
    }

    private async Task<Treatment?> PatchAsync(string id, JsonElement patchData, CancellationToken cancellationToken)
    {
        Treatment? merged = null;
        List<StateSpanCategory> kept = [];
        using var telling = _telling?.ByTheWriter();
        Treatment? held = null;
        var began = BeginAnnouncedWrite();
        var existing = await RefusingAsync(() => merged, () => RowsAsRead.WritingOverAsync(() => _store.EditAsync(id, async (stored, ct) =>
        {
            kept.Clear();
            held = null;
            var before = stored.ShallowCopy();
            // A client restates the type it reads, which is that of the dose alone when the upload is an exercise too.
            var eventType = stored.EventType;
            ApplyJsonPatch(stored, patchData, _processing);
            stored.EventType = eventType ?? stored.EventType;
            if (JsonMergePatch.NamesOf(patchData).Any(name => name is "carbs" or "fat" or "protein"))
                stored.UnreadDoses &= ~UnreadDoses.Carbs;
            merged = stored;
            var written = await _decomposer.EditBatchAsync([stored], WriteOrigin.Live, ct: ct);
            written.ThrowIfRejected(0);
            kept.AddRange(written.SpansKept.Values);
            if (written.HeldFoodLogs.Count == 0)
                return new TreatmentEdit(stored);

            // Reads serve the food log no more, and no client is to be told what it holds now.
            before.IsValid = false;
            held = before;
            return new TreatmentEdit(before);
        }, TreatmentWriteMode.Patch, cancellationToken)));
        if (existing is null) return null;

        // The merged record carries the upsert key, which the wire would coerce to a different
        // identifier than the create returned; AAPS stores the identifier from every response and
        // every pushed record, so the response and the event carry the record as reads serve it.
        // The upsert key is a stored legacy id, so it resolves exactly, with no hash scan.
        // Uncancellable, since the edit has committed.
        var served = held ?? await _store.GetByIdAsync(existing.Id ?? id, CancellationToken.None);
        if (kept.Count > 0)
            await RecordRejectedAsync(LeftOut([], [new KeptSpan<Treatment>(0, existing, kept[0])]));

        if (served is null && kept.Count > 0)
        {
            await _told.TellWriteAsync(ToldChanges.None, [], WrittenCopies(), began);
            served = existing;
        }
        else
        {
            if (served is null)
            {
                _logger.LogWarning("Patched treatment {Id} did not read back under its upsert key", id);
                served = existing;
            }

            await AnnounceEditAsync(served, existing.Id, began);
        }

        if (merged is not null && UnreadDoseFields.LostOfSent(merged) is { Count: > 0 } lost)
            await RecordRejectedAsync([TreatmentRefusal.ChangedInPart(_logger, merged, lost)]);

        return served;
    }

    /// <inheritdoc />
    public Task EditHeldFoodLogAsync(
        string id, Treatment? treatment, JsonElement patchData, CancellationToken cancellationToken = default) =>
        RowsAsRead.WritingOverAsync(async () =>
        {
            await WriteHeldFoodLogAsync(id, treatment, patchData, cancellationToken);
            return true;
        });

    private async Task WriteHeldFoodLogAsync(
        string id, Treatment? treatment, JsonElement patchData, CancellationToken cancellationToken)
    {
        if (await _store.GetHeldFoodLogAsync(id, cancellationToken) is not { } edited)
            return;

        if (treatment is null)
            ApplyJsonPatch(edited, patchData, _processing);
        else
            edited = treatment;
        if (edited.Carbs is null)
            return;

        // To the client the treatment is deleted, so nothing it adds beside the carbs is stored.
        var carbs = new Treatment
        {
            Id = id,
            EventType = TreatmentTypes.CarbCorrection,
            Mills = edited.Mills,
            UtcOffset = edited.UtcOffset,
            Carbs = edited.Carbs,
            Fat = edited.Fat,
            Protein = edited.Protein,
            CarbTime = edited.CarbTime,
            AbsorptionTime = edited.AbsorptionTime,
        };
        await CreateAsync([carbs], splitPreBolus: false, WriteOrigin.Live, TreatmentWriteMode.Edit, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The treatment is read again, as a change that failed part way has changed the one it was applied to.</remarks>
    public Task RecordUnreadChangeAsync(string id, JsonElement change, JsonSerializerOptions readWith) => RecordingUnreadAsync(async () =>
    {
        if ((await _store.GetToEditAsync(id, CancellationToken.None)
                ?? (await _store.GetUploadAsync(id, CancellationToken.None))?.Treatment) is { } stored
            && TreatmentRefusal.UnreadChange(_logger, stored, change, readWith) is { } refused)
            await RecordRejectedAsync([refused]);
    });

    /// <inheritdoc />
    public Task RecordUnreadUploadAsync(JsonElement body, JsonSerializerOptions readWith, string? id = null) =>
        RecordingUnreadAsync(() => RecordRejectedAsync(TreatmentRefusal.Unread(_logger, body, readWith, id)));

    /// <summary>
    /// Runs <paramref name="record"/>, whose failure is only logged: the refusal is answered as it was before this. An
    /// exception over what was sent can quote it, so its type alone is logged.
    /// </summary>
    private async Task RecordingUnreadAsync(Func<Task> record)
    {
        try
        {
            await record();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException || StoreFailure.Is(ex))
        {
            _logger.LogWarning("A refused treatment could not be kept in the rejected uploads: {Kind}", ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The documents that stayed are read before the change, which can take a record out of the duplicate group that names them.
    /// </remarks>
    public async Task<BulkWrite<T>> ChangingByConnectorAsync<T>(
        Func<Task<IReadOnlyCollection<Guid>>> rows, Func<Task<BulkWrite<T>>> change) where T : class, IV4Record
    {
        if (_meals is null || NightscoutPull.IsUnderWay)
            return await change();

        var stayed = await _store.GetStayedDocumentsAsync(await rows(), CancellationToken.None);
        return await CommittedWrite.HandingOnAsync(change, changed => _meals.SendChangedByConnectorAsync(changed.Updated, stayed));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The sink itself takes out the documents that stayed for a record. It finds them by its duplicate group, and those of
    /// a bolus or carbs that left it by the copies the row keeps.
    /// </remarks>
    public Task SendChangedByConnectorAsync<T>(IReadOnlyCollection<T> changed) where T : class, IV4Record =>
        _meals is null || changed.Count == 0 || NightscoutPull.IsUnderWay
            ? Task.CompletedTask
            : _meals.SendChangedByConnectorAsync(changed, new Dictionary<Guid, IReadOnlyList<SentDocument>>());

    /// <summary>
    /// <see cref="AnnounceWrittenAsync"/> of the edit written under <paramref name="key"/>, for each treatment reads serve
    /// of its upload.
    /// </summary>
    private async Task AnnounceEditAsync(Treatment written, string? key, long began)
    {
        var split = written.IsValid == false ? null : await ReadSplitUploadAsync(key, written.Id);
        if (split is { Served: [var first, ..] })
            await AnnounceWrittenAsync(first, began, [.. split.Served.Skip(1)], split.Upstream);
        else
            await AnnounceWrittenAsync(written, began);
    }

    /// <summary>The upload stored under <paramref name="key"/> when reads serve it as more than one treatment, or null when it could not be read.</summary>
    private async Task<SplitUpload?> ReadSplitUploadAsync(string? key, string? writtenId)
    {
        if (key is not { Length: > 0 })
            return null;

        try
        {
            return await _store.GetSplitUploadAsync(key, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "What is served beside the written treatment {Id} could not be read", writtenId);
            return null;
        }
    }

    /// <summary>
    /// Announces an edited treatment, or its delete when the edit carried <c>isValid: false</c>, which
    /// stores it deleted. Uncancellable, since the write has committed.
    /// </summary>
    /// <param name="written">The treatment as reads serve it.</param>
    /// <param name="began"><see cref="BeginAnnouncedWrite"/> of the edit.</param>
    /// <param name="beside">The other treatments reads serve of the same upload.</param>
    /// <param name="whole">The upload as one document, to send upstream in place of <paramref name="written"/>.</param>
    private async Task AnnounceWrittenAsync(
        Treatment written, long began, IReadOnlyList<Treatment>? beside = null, Treatment? whole = null)
    {
        var copies = WrittenCopies();
        if (written.IsValid == false)
        {
            await _told.TellWriteAsync(ToldChanges.None, [written], copies, began);
            await _events.OnDeletedAsync(written, CancellationToken.None);
            await SendTakenBackAsync(copies, _ => true);
            return;
        }

        var inserted = copies?.Inserted.SelectMany(ids => ids).ToHashSet();
        var told = await ServedAfterEditAsync(written, copies);
        if (beside is { Count: > 0 })
            told = told with { Changes = [.. told.Changes, .. beside.Select(other => new ServedChange(other, Created: false))] };
        var reshaped = await _told.TellWriteAsync(told, [], copies, began, inserted, inserted);
        var leadInserted = written.RecordId is { } lead && inserted?.Contains(lead) == true;
        await SendUpdatedUpstreamAsync(
            whole ?? written, copies, TakenOutOf(written, copies), GroupsByRow(told), began,
            byRow: leadInserted && written.EventType != TreatmentTypes.TempBasal && LacksItsCarbs(written));
        if (leadInserted)
            await SendMealsLeftUpstreamAsync(reshaped, copies, new HashSet<string?> { written.Id }, began);
        if (inserted?.Count > 0)
            await SendLeftOutAsync([written.LegacyId]);
    }

    /// <summary>Sends <see cref="V4TreatmentChanges.SendLeftOutAsync"/> for the records a write stored under <paramref name="keys"/>.</summary>
    private Task SendLeftOutAsync(IEnumerable<string?> keys) =>
        _meals is null || NightscoutPull.IsUnderWay
            ? Task.CompletedTask
            : _meals.SendLeftOutAsync([.. keys.OfType<string>().Where(key => key.Length > 0).Distinct(StringComparer.Ordinal)]);

    private static readonly IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> NoGroups = new Dictionary<Guid, IReadOnlyList<Guid>>();

    /// <summary>
    /// Sends a stored treatment upstream (<see cref="SendDocumentAsync"/>), so that upstream ends with what reads serve
    /// whatever other write changed it meanwhile (<see cref="OverlappingWrites"/>). It is read again only when another
    /// write noted it: before the send, one that is gone is not sent; after it, one that changed is sent again and the
    /// copy of one that is gone is removed.
    /// </summary>
    /// <param name="written">The treatment as the write left it.</param>
    /// <param name="copies">What the write did.</param>
    /// <param name="gone">The halves the write took out of it (<see cref="TakenOutOf"/>).</param>
    /// <param name="groups">The duplicate groups the write touched, since a delete notes the copy reads serve.</param>
    /// <param name="since">When the write began, or when its notes were last looked for.</param>
    /// <param name="byRow">Whether it goes as its rows say.</param>
    /// <param name="sent">Whether it has already gone upstream.</param>
    /// <remarks>Uncancellable, since the write has committed.</remarks>
    private async Task SendUpdatedUpstreamAsync(
        Treatment written, LinkedCopies? copies, IReadOnlyList<V4TreatmentChanges.Row> gone,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups, long since, bool byRow = false, bool sent = false)
    {
        HashSet<Guid> watched = [];
        HashSet<Guid> held = [];
        var began = since;
        Watch(written);
        var current = written;
        var settled = sent;
        while (true)
        {
            if (_overlapping?.TakeMoved(watched, ref since) is { Count: > 0 })
            {
                (var read, current) = await ReadForUpstreamAsync(written);
                if (!read)
                    return;

                // A write that changed the kind of the treatment stored it in another row.
                if (current is not null)
                    Watch(current);
            }
            else if (settled)
            {
                return;
            }

            if (current is not null)
            {
                // What the write inserted has a document of its own once it was sent.
                var changed = sent && copies is not null ? copies with { Inserted = LinkedCopies.None.Inserted } : copies;
                var (document, apart) = await SendDocumentAsync(current, changed, gone, byRow);
                if (apart)
                    return;
                if (document is not null)
                {
                    Watch(document);
                    sent = true;
                }
            }
            else if (sent && (await RemoveUpstreamAsync(written, held, overtakenSince: began)).StoredAgain is { } back)
            {
                current = back;
                Watch(back);
                settled = false;
                continue;
            }

            settled = true;
        }

        void Watch(Treatment treatment)
        {
            watched.UnionWith(RowsAndCopiesOf(treatment, groups));
            held.UnionWith(RowsOf(treatment));
        }
    }

    /// <summary>What to send upstream of <paramref name="written"/> now, or no treatment when it is not found.</summary>
    /// <remarks>
    /// A failed read answers no treatment either: a dose that may be deleted is not sent, and a copy already sent stays.
    /// A hidden copy is read by its own rows, since its id is served with another record's content. Carbs are looked for
    /// by their row first, as a bolus they are served apart from can hold their legacy id; those that joined a meal go
    /// as the meal, and a calculation that joined a dose as the dose.
    /// </remarks>
    private async Task<(bool Read, Treatment? Current)> ReadForUpstreamAsync(Treatment written)
    {
        if ((written.LegacyId ?? written.Id) is not { Length: > 0 } id)
            return (true, written);

        try
        {
            var now = await ReadingForUpstreamAsync(ReadAsync);
            if (now is not null)
                now.DataSource ??= written.DataSource;
            return (true, now);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Treatment {Id}, which an overlapping write changed, could not be read to send it upstream", id);
            return (false, null);
        }

        async Task<Treatment?> ReadAsync(ITreatmentStore store)
        {
            if (written is { HasDoseBeside: true, LegacyId: { } upload }
                && await _store.GetSplitUploadAsync(upload, CancellationToken.None) is { Upstream: { } whole })
                return whole;

            var now = written is { Insulin: null, Carbs: not null, RecordId: { } carbs }
                ? await store.GetByIdAsync(carbs.ToString(), CancellationToken.None)
                : null;
            now ??= await store.GetByIdAsync(id, CancellationToken.None);
            var isAnothers = now is not null && written.RecordId is { } row && now.RecordId != row && now.CarbsRecordId != row
                && !now.DosePartIds.Contains(row)
                && (written.LegacyId is null || now.LegacyId != written.LegacyId);
            return isAnothers
                ? (await store.GetUploadAsync(written.RecordId!.Value.ToString(), CancellationToken.None))?.Treatment
                : now;
        }
    }

    /// <summary>The audit actor of the reads that decide what goes upstream for a writer limited to the last day.</summary>
    private const string UpstreamReadActor = "treatment-upstream-read";

    /// <summary>
    /// Reads what upstream is to hold in a scope that reads as no one (<see cref="TenantJobScope"/>) when the writer's
    /// history clamp hides records: upstream holds them, and would be left with the old one or with half a meal. What is
    /// read goes upstream alone, and never into the answer.
    /// </summary>
    private async Task<T> ReadingForUpstreamAsync<T>(Func<ITreatmentStore, Task<T>> read)
    {
        if (_services?.GetService<ICategoryReadContext>() is not { IsHistoryClamped: true })
            return await read(_store);

        await using var job = TenantJobScope.Open(
            _services, _services.GetRequiredService<ITenantAccessor>().Context, UpstreamReadActor);
        return await read(job.ServiceProvider.GetRequiredService<ITreatmentStore>());
    }

    /// <summary>
    /// Removes upstream the documents of the deleted <paramref name="rows"/> of <paramref name="deleted"/>
    /// (<see cref="ITreatmentStore.GetDeletedDocumentsAsync"/>).
    /// </summary>
    /// <param name="deleted">The treatment as it was before the delete.</param>
    /// <param name="rows">Its rows.</param>
    /// <param name="overtakenSince">
    /// For a send that other writes deleted the treatment of, when it began: the rows went upstream as one document, and
    /// what those deletes leave there stays (<see cref="OverlappingWrites.OriginalsThatStay"/>).
    /// </param>
    /// <returns>
    /// The treatment, when it was stored again under one of the keys meanwhile: the removal may have taken the new document.
    /// And whether a document held the deleted half alone, beside a live one whose dose it need not hold
    /// (<see cref="DeletedDocument.LiveHalfHasNoOther"/>).
    /// </returns>
    /// <remarks>The delete has committed, so a failed read leaves the documents.</remarks>
    private async Task<(Treatment? StoredAgain, bool WentAlone)> RemoveUpstreamAsync(Treatment deleted, IReadOnlyCollection<Guid> rows, long? overtakenSince = null)
    {
        if (_upstreamDeletion is null || rows.Count == 0)
            return (null, false);

        var wentAlone = false;
        try
        {
            var gone = await _store.GetDeletedDocumentsAsync(rows, asOneDocument: overtakenSince is not null, CancellationToken.None);
            var stay = overtakenSince is { } since ? _overlapping?.OriginalsThatStay(gone, since) ?? [] : [];
            List<SentDocument> documents = [.. gone.Select(d => d.Document).Except(stay)];
            if (documents.Count == 0)
                return (null, false);

            wentAlone = gone.Any(d => d is { IsBesideALiveHalf: true, LiveHalfHasNoOther: false });
            await _upstreamDeletion.DeleteUpstreamAsync(deleted, documents, CancellationToken.None);
            // A live half beside the document was not stored again: it was never sent, or is held in another document.
            foreach (var document in documents.Except(gone.Where(d => d.IsBesideALiveHalf).Select(d => d.Document)))
            {
                if (await ReadingForUpstreamAsync(store => store.GetByIdAsync(document.Id, CancellationToken.None)) is { } back)
                    return (back, wentAlone);
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Whether a deleted treatment has a copy upstream could not be read");
        }

        return (null, wentAlone);
    }

    /// <summary>
    /// Sends upstream a treatment that <paramref name="copies"/> changed: half by half when it is a meal upstream does not
    /// hold as one document (<see cref="SendMealsApartAsync"/>), else as the document that holds it. A connector's that the
    /// write only left, and one to go <paramref name="byRow"/>, are sent as their rows say, which for a connector's own is
    /// not at all.
    /// </summary>
    /// <returns>The document sent, if any, and whether <see cref="V4TreatmentWrites"/> took it, which settles it itself.</returns>
    /// <remarks>The write has committed, so a failed read sends the treatment as it was written.</remarks>
    private async Task<(Treatment? Document, bool Apart)> SendDocumentAsync(
        Treatment written, LinkedCopies? copies, IReadOnlyList<V4TreatmentChanges.Row> gone, bool byRow)
    {
        if (await IsSentApartAsync(written, gone))
            return (null, true);

        var document = written;
        try
        {
            if (copies is not null && !IsFromASource && written is { Insulin: not null } or { Carbs: not null }
                && await _store.AreInTheDocumentOfAHiddenCopyAsync([.. RowsOf(written)], CancellationToken.None)
                && (await SendMealsApartAsync([written], copies, gone, _ => true)).Count > 0)
                return (null, true);
            if (await ReadingForUpstreamAsync(store => store.GetUpstreamDocumentAsync(written, CancellationToken.None)) is { } upstream)
                document = upstream.Treatment;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "The document upstream holds of treatment {Id} could not be read", written.Id);
        }

        if (document is null)
            return (null, false);
        if (!ReferenceEquals(document, written) && await IsSentApartAsync(document, []))
            return (null, true);

        // Upstream finds the document of a record without a legacy id by its own id.
        await _events.OnUpdatedAsync(ServedTreatmentEvents.Under(document, document.OwnId()), CancellationToken.None);
        return (document, false);

        async Task<bool> IsSentApartAsync(Treatment treatment, IReadOnlyList<V4TreatmentChanges.Row> taken) =>
            (await SendMealsApartAsync([treatment], copies, taken, _ => byRow)).Count > 0;
    }

    /// <summary>
    /// Sends upstream the meals a dose that carbs of theirs were sent with changed. Upstream holds such a meal as one
    /// document, and the carbs, which are in the document of the dose now, would count twice.
    /// </summary>
    private async Task SendMealsLeftUpstreamAsync(ServedReshape reshaped, LinkedCopies? copies, IReadOnlySet<string?> written, long began)
    {
        foreach (var left in reshaped.Changes.Where(change => change is { Created: false, OnlyStamped: false } && !written.Contains(change.Served.Id)))
            await SendUpdatedUpstreamAsync(
                left.Served, copies, [], NoGroups, began, byRow: V4TreatmentChanges.IsOfAConnector(left.Served.DataSource));
    }

    /// <summary>
    /// What a client is told of the edited treatment <paramref name="written"/>. An edited temp basal is served by its
    /// own row and stays in its duplicate group wherever the edit moves it, so that group is always read. One an edit
    /// re-typed is served from a record it inserted, under an id no client holds.
    /// </summary>
    private async Task<ToldChanges> ServedAfterEditAsync(Treatment written, LinkedCopies? copies)
    {
        if (copies is null || written is not { EventType: TreatmentTypes.TempBasal, RecordId: { } id })
        {
            var inserted = written.RecordId is { } lead && copies?.Inserted.Any(ids => ids.Contains(lead)) == true
                && !copies.Joined.Any(ids => ids.Contains(lead));
            return await WithCarbsTakenAsync(new ToldChanges([new ServedChange(written, inserted)]), written, copies);
        }

        var row = new StoredTreatmentRow(typeof(TempBasal), id);
        var stored = new StoredTreatment.Served(written, id)
        {
            Updated = true,
            Source = written.DataSource,
            NamedBy = row,
            UpdatedRows = [id],
        };
        return await ServedChangesAsync(
            [stored], [new ServedChange(written, Created: false)], LinkedCopies.None, new HashSet<StoredTreatmentRow> { row });
    }

    /// <summary>
    /// <paramref name="told"/> with what the carbs an edit gave <paramref name="written"/> changed of the treatments that
    /// held a copy of them: the delete of carbs served on their own, or the meal of another bolus, which has none now.
    /// </summary>
    private async Task<ToldChanges> WithCarbsTakenAsync(ToldChanges told, Treatment written, LinkedCopies? copies)
    {
        if (copies is null || written.CarbsRecordId is null || copies.Hidden.Count + copies.Joined.Count == 0)
            return told;

        // Only a row the edit inserted is linked, so an edit of a stored copy takes nothing over.
        var inserted = copies.Inserted.SelectMany(ids => ids).ToHashSet();
        if (!inserted.Overlaps(new[] { written.RecordId, written.CarbsRecordId }.OfType<Guid>()))
            return told;

        try
        {
            var served = await _store.ReadServedCopiesAsync(
                new CopyWrite(
                    copies, inserted, new HashSet<Guid>(),
                    Array.Empty<StoredTreatmentRow>().ToLookup(row => row.Model, row => row.Id)),
                CancellationToken.None);
            return told with
            {
                Changes = [.. told.Changes, .. served.Changes.Where(change => change.Served.Id != written.Id)],
                Groups = served.Groups,
                Untold = served.Untold,
                Removed = served.Removed,
            };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "The duplicate groups of the edited treatment {Id} could not be read", written.Id);
            return told;
        }
    }

    /// <summary>
    /// Merges <paramref name="patchData"/> into <paramref name="treatment"/>, moving it as
    /// <see cref="LegacyRetime"/> does on every path, and sanitizes the fields it names.
    /// </summary>
    /// <exception cref="UnreadablePatchException">
    /// The patch cannot be merged, or it names a <c>created_at</c> that leaves no time: a dose is never
    /// dated now by a patch that meant to move it.
    /// </exception>
    internal static void ApplyJsonPatch(
        Treatment treatment, JsonElement patchData, IDocumentProcessingService processing)
    {
        var originalId = treatment.Id;

        var before = UploadedRest.StandingOf(treatment);
        var fields = JsonMergePatch.NamesOf(patchData);
        if (!LegacyRetime.Change(treatment, fields, () => JsonMergePatch.ApplyClientPatch(treatment, patchData, (patched, patch) => UnreadDoseFields.KeepSent(patched, patch)), processing))
            throw new UnreadablePatchException("The patch leaves created_at with no time.");
        processing.SanitizeNamed(treatment, fields);
        treatment.SettleEditedLength(fields);
        UploadedRest.DropOutdated(treatment, before, fields);

        // A PATCH updates the record identified by the URL; it never changes identity. Restore the
        // upsert key even if the client echoed an _id in the body (AAPS sends the derived ObjectId,
        // which would otherwise defeat the re-key and duplicate the record).
        treatment.Id = originalId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The only delete of a person that removes the upstream copy (<see cref="ITreatmentUpstreamDeletion"/>): a bulk
    /// delete would send one request per record. A send of the treatment that overlaps any other delete removes the copy
    /// Nocturne stored, and leaves the original of another writer (<see cref="SendUpdatedUpstreamAsync"/>).
    /// </remarks>
    public async Task<bool> DeleteTreatmentAsync(string id, CancellationToken cancellationToken = default)
    {
        using var telling = _telling?.ByTheWriter();
        var began = BeginAnnouncedWrite();
        if (await _store.DeleteAsync(id, cancellationToken) is not { } deletion)
            return false;

        var copies = WrittenCopies();
        await _told.TellWriteAsync(ToldChanges.None, deletion.Served is { } gone ? [gone] : [], copies, began);
        if (deletion.Served is null)
        {
            if (_meals is not null && copies?.DeletedRows.Any(row => HiddenTreatmentCopies.IsDose(row.Record)) == true)
                await _meals.SendMealsAsync([], copies, copies.DeletedRows);
            return true;
        }

        await _events.OnDeletedAsync(deletion.Served, CancellationToken.None);
        Guid[] rows = [.. (copies?.Deleted.SelectMany(ids => ids) ?? []).Union(RowsOf(deletion.Served))];
        _overlapping?.NoteUpstreamDelete(rows);
        var (back, wentAlone) = await RemoveUpstreamAsync(deletion.Served, rows);
        if (back is not null)
            await SendUpdatedUpstreamAsync(back, null, [], NoGroups, began);

        // A copy hidden behind what was deleted went with it, and can have been in the document of a meal.
        if (_meals is not null && copies is not null
            && copies.DeletedRows.Where(row => copies.DeletedCopies.Contains(row.Id) && row.CorrelationId is not null).ToList() is { Count: > 0 } hidden)
            await _meals.SendMealsAsync([], copies, hidden);

        // Upstream holds a meal as one document, which has the deleted carbs until it is sent again. Beside carbs that went
        // alone, a hidden bolus is sent only when no other document holds its dose.
        if (deletion.LeftId is { } leftId && !(wentAlone && deletion.LeftHidden is not null)
            && (deletion.LeftHidden
                ?? await ReadingForUpstreamAsync(store => store.GetByIdAsync(leftId, CancellationToken.None))) is { } left)
            await SendUpdatedUpstreamAsync(
                left, copies, deletion.LeftHidden is null ? TakenOutOf(left, copies) : [.. DeletedHalves(copies)], NoGroups, began,
                byRow: deletion.LeftHidden is not null || V4TreatmentChanges.IsOfAConnector(left.DataSource));

        return true;
    }

    /// <inheritdoc />
    /// <remarks>Upstream is told as of an upload with <c>isValid: false</c>, whichever way the app took it back.</remarks>
    public async Task<bool> TakeBackTreatmentAsync(string id, CancellationToken cancellationToken = default)
    {
        using var telling = _telling?.ByTheWriter();
        var began = BeginAnnouncedWrite();
        if (await _store.TakeBackAsync(id, cancellationToken) is not { } deletion)
            return false;

        var copies = WrittenCopies();
        await _told.TellWriteAsync(ToldChanges.None, deletion.Served is { } gone ? [gone] : [], copies, began);
        if (deletion.Served is not null)
            await _events.OnDeletedAsync(deletion.Served, CancellationToken.None);
        await SendTakenBackAsync(copies, _ => true);
        return true;
    }

    /// <inheritdoc />
    public async Task<long?> DeleteTrioOverrideAsync(long startMills, CancellationToken cancellationToken = default)
    {
        var atStart = await _store.GetByRangeAsync(startMills, startMills, cancellationToken);
        var exercises = atStart.Where(t => t.Mills == startMills && t.EventType == TreatmentTypes.Exercise).ToArray();
        if (exercises.Length == 0)
            return 0;
        if (exercises is not [{ Id: { Length: > 0 } } run] || !run.IsTrioExercise())
            return null;

        return await DeleteMatchingTreatmentsAsync(exercises, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken cancellationToken = default) =>
        _decomposer.GetPumpSuspensionInputsAsync(from, storedAfter, count, cancellationToken);

    /// <inheritdoc />
    public Task SettleDeletedPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds) =>
        _decomposer.SettleDeletedPumpEventsAsync(deviceEventIds);

    /// <inheritdoc />
    public Task SettleWithdrawnPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds, DateTime? auditedSince) =>
        _decomposer.SettleWithdrawnPumpEventsAsync(deviceEventIds, auditedSince);

    /// <inheritdoc />
    public Task SettleGonePumpStatusesAsync(IReadOnlyCollection<Core.Models.V4.PumpSnapshot> statuses, WriteOrigin origin) =>
        _decomposer.SettleGonePumpStatusesAsync(statuses, origin);

    /// <inheritdoc />
    public Task<int> RemovePumpSuspensionsAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        _decomposer.RemovePumpSuspensionsAsync(keys, cancellationToken);

    /// <inheritdoc />
    public Task<T> EditPumpEventsAsync<T>(
        IReadOnlyCollection<(Core.Models.V4.DeviceEvent Stored, Core.Models.V4.DeviceEvent Sent)> edits, Func<Task<T>> write) =>
        _decomposer.EditPumpEventsAsync(edits, write);

    /// <inheritdoc />
    public Task FoldRestoredPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds) =>
        _decomposer.FoldRestoredPumpEventsAsync(deviceEventIds);

    /// <inheritdoc />
    public Task ReplayPumpSuspensionsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin,
        CancellationToken cancellationToken = default) =>
        _decomposer.ReplayPumpSuspensionsAsync(deviceEventIds, origin, cancellationToken);

    /// <inheritdoc />
    public Task FoldPumpSuspensionsAsync(
        IReadOnlyList<Core.Models.V4.DeviceEvent> stored, WriteOrigin origin, CancellationToken cancellationToken = default) =>
        _decomposer.FoldPumpSuspensionsAsync(stored, origin, cancellationToken);

    /// <inheritdoc />
    public Task MovePumpSuspensionsAsync(
        IReadOnlyCollection<Core.Models.V4.DeviceEvent> redated, WriteOrigin origin, CancellationToken cancellationToken = default) =>
        _decomposer.MovePumpSuspensionsAsync(redated, origin, cancellationToken);

    /// <inheritdoc />
    /// <returns>The number of treatments deleted.</returns>
    public async Task<long> DeleteTreatmentsAsync(
        string? find = null, CancellationToken cancellationToken = default)
    {
        // Field filters (eventType, enteredBy, …) don't survive the decomposer's coarse by-time
        // sweep — it would delete every record type in the window. Resolve the matching
        // treatments through the filtered read path instead and delete them individually, which
        // also removes correlated siblings (e.g. a meal bolus's carb) via LegacyId.
        if (FindQuery.Parse(find).HasFieldFilters)
        {
            var matching = await _store.QueryAsync(
                new TreatmentQuery { Find = find, Count = int.MaxValue }, cancellationToken);
            return await DeleteMatchingTreatmentsAsync(matching, cancellationToken);
        }

        return await AnnouncingAsync(
            () => _decomposer.GetRowsInWindowAsync(find, cancellationToken),
            () => _decomposer.BulkDeleteAsync(find, WriteOrigin.Live, cancellationToken),
            cancellationToken);
    }

    private async Task<long> DeleteMatchingTreatmentsAsync(IReadOnlyList<Treatment> matching, CancellationToken ct)
    {
        long deleted = 0;
        // A find that names isValid also reads deleted treatments, which are already gone.
        foreach (var treatment in matching.Where(t => !string.IsNullOrEmpty(t.Id) && t.IsValid != false))
        {
            using var telling = _telling?.ByTheWriter();
            var began = BeginAnnouncedWrite();
            if (await _store.DeleteAsync(treatment.Id!, ct) is { } deletion)
            {
                deleted++;
                treatment.Copies = deletion.Served?.Copies;
                await _told.TellWriteAsync(ToldChanges.None, [treatment], WrittenCopies(), began);
                await _events.OnDeletedAsync(treatment, CancellationToken.None);
            }
        }

        return deleted;
    }
}
