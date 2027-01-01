using System.Collections.Concurrent;
using Nocturne.API.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The rows of treatments one V4 action wrote, as the repositories report them, for <see cref="V4TreatmentWrites"/>, and
/// the meals a v1 or v3 write left joined from records that do not go upstream as one (<see cref="SendMealsAsync"/>), and
/// the records a connector changed in place (<see cref="SendChangedByConnectorAsync"/>), and the carbs whose food changed
/// outside an action (<see cref="SendFoodsAsync"/>).
/// The activities written go with them, for <see cref="V4ActivityWrites"/>.
/// It is apart from it because every repository depends on its subscribers, so one cannot depend on a repository.
/// </summary>
/// <remarks>
/// The send goes on after the answer (<see cref="DetachedUpstreamSend"/>), and reads past the clamp of a member limited
/// to the last day, who may write a dose dated before it. A send that is lost or that the upstream refused is not made
/// again: the next edit of the treatment sends it, and a deleted one keeps its copy.
/// </remarks>
internal sealed class V4TreatmentChanges(
    IServiceScopeFactory scopes, ITenantAccessor tenant, ILogger<V4TreatmentChanges> logger) : IRecordChangeSubscriber, IV4TreatmentWrites
{
    private const string AuditEndpoint = "write-back:v4";

    /// <summary>
    /// A stored row of a treatment. <paramref name="Key"/> is what upstream finds its own document by: its legacy id, else
    /// its uuid.
    /// </summary>
    internal sealed record Row(Type Model, Guid Id, long Mills, string Key, string? LegacyId, Guid? CorrelationId, string? DataSource, object Record);

    public ConcurrentDictionary<Guid, Row> Written { get; } = new();
    public ConcurrentDictionary<Guid, Row> Deleted { get; } = new();
    public ConcurrentDictionary<Guid, byte> Created { get; } = new();

    /// <summary>The correlation ids a record left, whose meals are then others, each with the record.</summary>
    public ConcurrentDictionary<(Guid Group, Guid Record), byte> LeftGroups { get; } = new();

    /// <summary>The carb intakes whose foods were written, which give the treatment they are served as its food type, fat and protein.</summary>
    public ConcurrentDictionary<Guid, byte> CarbsWithFoods { get; } = new();

    /// <summary>The device events whose site was written, which gives the treatment they are served as its location and arrow.</summary>
    public ConcurrentDictionary<Guid, byte> EventsWithSites { get; } = new();

    /// <summary>
    /// The rows whose dose or time a v1 or v3 write gave, of which only those in one of its meals are sent; null for a V4
    /// action, whose <see cref="Written"/> holds them all.
    /// </summary>
    public IReadOnlySet<Guid>? Touched { get; init; }

    /// <summary>
    /// Whether an app or a connector took the <see cref="Deleted"/> rows back, which says nothing of a copy another source
    /// sent: a record one still reports stays upstream.
    /// </summary>
    public bool AreTakenBack { get; init; }

    /// <summary>
    /// Whether only the rows that upstream holds already are sent: a connector's own change corrects their documents
    /// and gives upstream nothing new.
    /// </summary>
    public bool OnlySent { get; init; }

    /// <summary>
    /// The documents that had stayed for a <see cref="Written"/> row before a connector changed it, which its own takes the
    /// place of (<see cref="IWriteBackSentRecords.GetStayedDocumentsAsync"/>).
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>> Stayed { get; init; } = new Dictionary<Guid, IReadOnlyList<SentDocument>>();

    /// <summary>
    /// The rows stored under the key of a document while it was removed, which may have taken their new one: they are sent
    /// whatever else says that they stay here.
    /// </summary>
    public ConcurrentDictionary<Guid, byte> StoredAgain { get; } = new();

    /// <summary>
    /// The keys of the records an upload stored. When an app had taken such a record back, its document may have stayed for
    /// a dose another source reports (<see cref="IWriteBackSentRecords.GetCopiesOfTakenBackAsync"/>). The upload wrote over
    /// it, so that dose is sent in a document of its own.
    /// </summary>
    public IReadOnlyCollection<string> SentAgain { get; init; } = [];

    /// <summary>The rows whose dose the document of another record holds, so that their own goes without it.</summary>
    public ConcurrentDictionary<Guid, byte> HeldElsewhere { get; } = new();

    /// <summary>The boluses whose meal goes onto a document that had stayed for them, and not onto that of their key.</summary>
    public ConcurrentDictionary<Guid, byte> OnStayedDocument { get; } = new();

    /// <summary>The boluses whose meal stays in the document of their key, beside another app's of the same dose.</summary>
    public ConcurrentDictionary<Guid, byte> OnItsOwnDocument { get; } = new();

    /// <summary>
    /// The rows that still report a dose of a meal that was taken back, and whose document may hold the rest of the meal.
    /// </summary>
    public ConcurrentDictionary<Guid, byte> StillReported { get; } = new();

    /// <summary>Whether a connector stored the record, other than the Nightscout one, whose records upstream holds itself.</summary>
    public static bool IsOfAConnector(string? dataSource) =>
        DataSources.IsConnector(dataSource) && !DataSources.IsNightscoutConnector(dataSource);

    /// <summary>The activities written, by the id each is served under (<see cref="ActivityKeyOf"/>).</summary>
    public ConcurrentDictionary<string, byte> Activities { get; } = new(StringComparer.Ordinal);

    /// <summary>The rows of the activities a connector deleted. A delete of a person goes upstream with the delete itself (<see cref="IUpstreamDeletion{T}"/>).</summary>
    public IReadOnlyCollection<Guid> DeletedActivities { get; init; } = [];

    /// <summary>Whether what the scope writes is kept, which it is only during a V4 action.</summary>
    private bool _collecting;

    public bool IsEmpty => Written.IsEmpty && Deleted.IsEmpty && LeftGroups.IsEmpty && CarbsWithFoods.IsEmpty && EventsWithSites.IsEmpty;

    private bool HasActivities => !Activities.IsEmpty || DeletedActivities.Count > 0;

    public void Begin() => _collecting = true;

    public async Task EndAsync()
    {
        _collecting = false;
        if (!IsEmpty || HasActivities)
            await DetachedUpstreamSend.BeforeAnswerAsync(SendExpectedAsync());

        async Task SendExpectedAsync()
        {
            try
            {
                await SendApartAsync();
            }
            finally
            {
                V4TreatmentWrites.NoLonger(this);
            }
        }
    }

    /// <summary>
    /// Sends the meals <paramref name="served"/>, as a V4 action that edited them does: each half to the document that
    /// holds it. It is not bounded in time, since a v1 or v3 delete that follows does not wait for it.
    /// </summary>
    /// <param name="served">The meals, or what is left of one, each named by its bolus, or by its carbs when they are left.</param>
    /// <param name="written">What the write did.</param>
    /// <param name="gone">The halves it took out of them.</param>
    public Task SendMealsAsync(IReadOnlyCollection<Treatment> served, LinkedCopies written, IReadOnlyCollection<Row> gone)
    {
        var meals = new V4TreatmentChanges(scopes, tenant, logger) { Touched = written.Dosed };
        foreach (var treatment in served)
        {
            if (treatment.RecordId is { } id)
                meals.Written[id] = new Row(
                    treatment.Insulin is null && treatment.Carbs is not null ? typeof(CarbIntake) : typeof(Bolus),
                    id, treatment.Mills, id.ToString(), null, null, null, treatment);
        }

        foreach (var id in written.Inserted.SelectMany(ids => ids))
            meals.Created[id] = 0;
        foreach (var half in gone)
            meals.Deleted[half.Id] = half;
        return meals.SendApartAsync();
    }

    /// <summary>
    /// Sends that an app took back <paramref name="rows"/>, records and what was deleted with them: the documents
    /// write-back sent of them go, and carbs that stay get one of their own. As <see cref="SendMealsAsync"/>, it is not
    /// bounded in time: what the upload sends next may take the place of what goes.
    /// </summary>
    public Task SendTakenBackAsync(IReadOnlyCollection<Row> rows)
    {
        var takenBack = new V4TreatmentChanges(scopes, tenant, logger) { Touched = new HashSet<Guid>(), AreTakenBack = true };
        foreach (var row in rows)
            takenBack.Deleted[row.Id] = row;
        return takenBack.SendApartAsync();
    }

    /// <summary>
    /// Gives what the documents of the records under <paramref name="keys"/>, which an app stored, had held of others
    /// documents of its own (<see cref="SentAgain"/>). It goes after the records themselves: up to 15.0.6 their documents
    /// are written by time and event type, which those can share.
    /// </summary>
    public Task SendLeftOutAsync(IReadOnlyCollection<string> keys) =>
        keys.Count == 0
            ? Task.CompletedTask
            : new V4TreatmentChanges(scopes, tenant, logger) { SentAgain = keys }.SendApartAsync();

    /// <summary>Sends what <see cref="ITreatmentService.ChangingByConnectorAsync"/> changed.</summary>
    public Task SendChangedByConnectorAsync(
        IReadOnlyCollection<IV4Record> changed, IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>> stayed) =>
        SendChangedRowsAsync([.. changed.Select(RowOf).OfType<Row>()], stayed);

    /// <summary>Sends the state spans among what a connector wrote (<see cref="ITreatmentService.WritingByConnectorAsync"/>).</summary>
    public Task SendSpansChangedByConnectorAsync(IReadOnlyCollection<Row> changed) =>
        SendChangedRowsAsync(changed, new Dictionary<Guid, IReadOnlyList<SentDocument>>());

    private Task SendChangedRowsAsync(
        IReadOnlyCollection<Row> changed, IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>> stayed)
    {
        var changes = new V4TreatmentChanges(scopes, tenant, logger) { OnlySent = true, Stayed = stayed };
        foreach (var row in changed)
            changes.Written[row.Id] = row;
        return changes.IsEmpty ? Task.CompletedTask : changes.SendApartAsync();
    }

    /// <summary>
    /// Sends the treatments of <paramref name="carbIntakes"/>, whose food changed and not their carbs, but for those this
    /// action sends itself (<see cref="FoodsWritten"/>). Only a document upstream accepted from here is written
    /// (<see cref="OnlySent"/>).
    /// </summary>
    /// <remarks>A food that a pull of Nightscout renamed is sent too: Nightscout keeps the name in its treatments.</remarks>
    public Task SendFoodsAsync(IEnumerable<Guid> carbIntakes)
    {
        var changes = new V4TreatmentChanges(scopes, tenant, logger) { OnlySent = true };
        foreach (var id in carbIntakes.Where(id => !CarbsWithFoods.ContainsKey(id)))
            changes.CarbsWithFoods[id] = 0;
        return changes.IsEmpty ? Task.CompletedTask : DetachedUpstreamSend.BeforeAnswerAsync(changes.SendApartAsync());
    }

    /// <summary>
    /// Sends that a connector deleted <paramref name="rows"/>, which takes back what its source reported, as
    /// <see cref="SendTakenBackAsync"/> does for an app.
    /// </summary>
    public Task SendDeletedByConnectorAsync(IReadOnlyCollection<Row> rows)
    {
        var changes = new V4TreatmentChanges(scopes, tenant, logger) { OnlySent = true, AreTakenBack = true };
        foreach (var row in rows)
            changes.Deleted[row.Id] = row;
        return changes.IsEmpty ? Task.CompletedTask : changes.SendApartAsync();
    }

    /// <summary>
    /// Sends the activities a connector wrote, by the ids they are served under, and takes those it deleted out of
    /// upstream, by their rows. Only what upstream already accepted is sent or removed.
    /// </summary>
    public Task SendActivitiesByConnectorAsync(IReadOnlyCollection<string> written, IReadOnlyCollection<Guid> deleted)
    {
        var changes = new V4TreatmentChanges(scopes, tenant, logger) { OnlySent = true, DeletedActivities = deleted };
        foreach (var id in written)
            changes.Activities[id] = 0;
        return changes.HasActivities ? changes.SendApartAsync() : Task.CompletedTask;
    }

    private Task SendApartAsync() => DetachedUpstreamSend.RunAsync(
        scopes, tenant.Context, AuditEndpoint,
        async services =>
        {
            try
            {
                if (!IsEmpty || SentAgain.Count > 0)
                    await services.GetRequiredService<V4TreatmentWrites>().SendAsync(this);
            }
            finally
            {
                if (HasActivities)
                    await services.GetRequiredService<V4ActivityWrites>().SendAsync(this);
            }
        },
        ex => logger.LogWarning(
            ex, "{Written} written and {Deleted} deleted treatment records and {Activities} activities were not sent upstream",
            Written.Count, Deleted.Count, Activities.Count + DeletedActivities.Count));

    public void Regrouped(IV4Record moved, Guid? left)
    {
        if (!_collecting || RowOf(moved) is not { } row)
            return;

        Written[row.Id] = row;
        // Only the leaving of a dose changes what the rest of its group is sent as.
        if (left is { } group && (moved is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(moved)))
            LeftGroups[(group, row.Id)] = 0;
    }

    public void FoodsWritten(Guid carbIntakeId)
    {
        if (_collecting)
            CarbsWithFoods[carbIntakeId] = 0;
    }

    public void SiteWritten(Guid deviceEventId)
    {
        if (_collecting)
            EventsWithSites[deviceEventId] = 0;
    }

    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (!_collecting)
            return Task.CompletedTask;

        foreach (var change in batch.Changes.Where(c => c.Origin == WriteOrigin.Live))
        {
            foreach (var row in change.Created.Select(RowOf).OfType<Row>())
            {
                Created[row.Id] = 0;
                Written[row.Id] = row;
            }

            foreach (var row in change.Updated.Select(RowOf).OfType<Row>())
                Written[row.Id] = row;
            foreach (var row in change.Deleted.Select(DeletedRowOf).OfType<Row>())
                Deleted[row.Id] = row;
            foreach (var id in change.Created.Concat(change.Updated).Select(ActivityKeyOf).OfType<string>())
                Activities[id] = 0;
        }

        if (!IsEmpty)
            V4TreatmentWrites.Expect(this, tenant.TenantId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// <see cref="RowOf"/>, or the row of a profile switch v1 and v3 served, whose document goes with it. A write of one
    /// through V4 is not sent, so it has none there.
    /// </summary>
    public static Row? DeletedRowOf(object record) => record is ProfileActivation { LegacyId: { Length: > 0 } legacyId } activation
        ? new(typeof(ProfileActivation), activation.Id, activation.Mills, legacyId, legacyId, activation.CorrelationId, activation.DataSource, activation)
        : RowOf(record);

    /// <summary>
    /// The id v1 serves <paramref name="record"/> under as an activity, or null for one that it does not. A night of another
    /// source than an activity is not told apart here: upstream holds none of those.
    /// </summary>
    public static string? ActivityKeyOf(object record) => record switch
    {
        StateSpan span when IsActivity(span) => span.OriginalId ?? span.RecordId?.ToString(),
        SleepSession night => night.Id,
        HeartRate heartRate => heartRate.Id,
        StepCount steps => steps.Id,
        _ => null,
    };

    public static bool IsActivity(StateSpan span) =>
        ActivityStateSpanMapper.IsActivityStateSpan(span) && !span.Metadata.IsFromTreatment();

    public static Row? RowOf(object record) => record switch
    {
        DeviceEvent { IsInferred: true } or ProfileActivation => null,
        IV4Record v4 when LegacyTreatmentTables.Models.Contains(v4.GetType()) =>
            new(v4.GetType(), v4.Id, v4.Mills, v4.LegacyId ?? v4.Id.ToString(), v4.LegacyId, v4.CorrelationId, v4.DataSource, v4),
        StateSpan { RecordId: { } id, OriginalId: { } legacyId } span when LegacyTreatmentTables.ServesStateSpan(span) =>
            new(typeof(StateSpan), id, span.StartMills, legacyId, legacyId, null, span.Source, span),
        _ => null,
    };
}
