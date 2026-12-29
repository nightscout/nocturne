using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Realtime;

/// <summary>How a live write tells the clients of a legacy collection of one document.</summary>
/// <param name="Create">Sends a document its clients do not hold.</param>
/// <param name="Update">Sends a document its clients hold.</param>
/// <param name="Delete">Sends the delete of an id, with the document where the write has it.</param>
internal sealed record DocumentSends(
    Func<object, Task> Create, Func<object, Task> Update, Func<string, object?, Task> Delete);

/// <summary>
/// Sends the documents of the legacy collections and the health series so that the last message says what reads serve,
/// whatever other write changed them meanwhile (<see cref="OverlappingWrites"/>).
/// </summary>
/// <remarks>
/// A document is noted by the id the wire carries, since its rows can be of several tables. It is read in a scope that
/// reads as no one: one that the writer's history clamp hides would otherwise read as deleted, and clients would drop it.
/// <para>
/// Settings are left out: AAPS acts on a command in one when its event arrives, so an event sent again could run a
/// command twice.
/// </para>
/// <para>
/// A write counts as overlapped from the start of its scope, so in a sync a document that someone else changed earlier in
/// the same sync is read and sent once more, as reads serve it.
/// </para>
/// </remarks>
internal sealed class ServedDocuments(
    OverlappingWrites writes, IServiceScopeFactory scopes, ITenantAccessor tenant, ICategoryReadContext writer,
    ILogger<ServedDocuments> logger)
{
    private const string Actor = "overlapping-write:read";

    /// <summary>
    /// A document reads serve, <c>null</c> for one that is not stored any more, or nothing for one that is stored
    /// but that this id does not serve.
    /// </summary>
    private delegate Task<(bool Known, object? Document)> Read(IServiceProvider services, string id);

    private static readonly IReadOnlyDictionary<Type, Read> Reads = new Dictionary<Type, Read>
    {
        [typeof(Entry)] = ReadEntryAsync,
        [typeof(DeviceStatus)] = ReadStatusAsync,
        [typeof(Activity)] = async (services, id) =>
            await services.GetRequiredService<IActivityService>().GetStoredActivitiesAsync(id, CancellationToken.None) switch
            {
                [] => (true, null),
                [var one] => (true, one),
                // Records of two kinds share the id, and which of them the write sent is not known.
                _ => (false, null),
            },
        [typeof(Profile)] = async (services, id) =>
            (true, await services.GetRequiredService<IProfileProjectionService>().GetProfileByIdAsync(id, CancellationToken.None)),
        [typeof(Food)] = async (services, id) =>
            (true, await services.GetRequiredService<IFoodRepository>().GetFoodByIdAsync(id, CancellationToken.None)),
        [typeof(HeartRate)] = async (services, id) =>
            (true, await services.GetRequiredService<IHeartRateService>().GetHeartRateByIdAsync(id, CancellationToken.None)),
        [typeof(StepCount)] = async (services, id) =>
            (true, await services.GetRequiredService<IStepCountService>().GetStepCountByIdAsync(id, CancellationToken.None)),
        [typeof(BodyWeight)] = async (services, id) =>
            (true, await services.GetRequiredService<IBodyWeightService>().GetBodyWeightByIdAsync(id, CancellationToken.None)),
        [typeof(FluidIntake)] = async (services, id) =>
            (true, await services.GetRequiredService<IFluidIntakeService>().GetFluidIntakeByIdAsync(id, CancellationToken.None)),
    };

    /// <summary>Whether documents of <paramref name="document"/> are corrected.</summary>
    public static bool Corrects(Type document) => Reads.ContainsKey(document);

    /// <summary>The id a document is read by, or <c>null</c> for one without any.</summary>
    public static string? IdOf(object document) => document switch
    {
        IProcessableDocument processable => processable.Id,
        Food food => food.Id,
        Profile profile => profile.Id,
        _ => null,
    } is { Length: > 0 } named ? named : null;

    /// <inheritdoc cref="OverlappingWrites.Begin"/>
    public long Begin() => writes.Begin();

    /// <summary>Tells overlapping writes that this one changed the documents <paramref name="ids"/> name.</summary>
    public void Note(IEnumerable<string> ids) => writes.Note([.. ids.Select(KeyOf).Distinct()]);

    /// <summary><see cref="Note"/> for a delete that goes upstream too (<see cref="OverlappingWrites.NoteUpstreamDelete"/>).</summary>
    public void NoteUpstreamDelete(IReadOnlyCollection<string> ids)
    {
        // First, so that a send that finds the other finds it too.
        writes.NoteUpstreamDelete([.. ids.Select(KeyOf).Distinct()]);
        Note(ids);
    }

    /// <inheritdoc cref="OverlappingWrites.IsDeletedUpstream"/>
    public bool IsDeletedUpstream(string id, long? since) => writes.IsDeletedUpstream(KeyOf(id), since);

    /// <summary>
    /// <paramref name="answered"/> for the events of their write, with those <paramref name="leftOut"/> picks as they are
    /// stored. A writer whose history clamp hides a record is answered only what they sent of it: told of that, clients and
    /// upstream would lose what the record kept. No clamped credential receives the events.
    /// </summary>
    /// <param name="answered">What the write answered.</param>
    /// <param name="leftOut">Whether a document may keep something the writer left out.</param>
    public async Task<IReadOnlyList<T>> AsStoredAsync<T>(IReadOnlyList<T> answered, Func<T, bool> leftOut) where T : class
    {
        if (!writer.IsHistoryClamped || !answered.Any(leftOut))
            return answered;

        try
        {
            var stored = await ReadAsync(typeof(T), answered.Where(leftOut).Select(IdOf).OfType<string>().Distinct(StringComparer.Ordinal));
            return [.. answered.Select(item => IdOf(item) is { } id && stored.GetValueOrDefault(id) is T now ? now : item)];
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "{Count} documents a clamped writer changed could not be read before they are sent", answered.Count);
            return answered;
        }
    }

    /// <summary>
    /// Runs <paramref name="send"/>, the live events of a committed write, then sends each document another write
    /// changed too as reads serve it now, or its delete.
    /// </summary>
    /// <param name="document">The type of the documents.</param>
    /// <param name="written">The documents the write created or updated.</param>
    /// <param name="deleted">The ids it deleted, each with the document where the write has it.</param>
    /// <param name="send">Sends the events of the write.</param>
    /// <param name="sends">Sends one document.</param>
    public async Task AnnounceAsync(
        Type document, IEnumerable<object> written, IEnumerable<(string Id, object? Document)> deleted, Func<Task> send,
        DocumentSends sends)
    {
        var held = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var item in written)
            if (IdOf(item) is { } id)
                held[id] = item;
        var gone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, item) in deleted)
        {
            held[id] = item;
            gone.Add(id);
        }

        Note(held.Keys);
        try
        {
            await send();
        }
        finally
        {
            await CorrectAsync(document, [.. held.Keys], async (id, now) =>
            {
                if (now is null)
                {
                    await sends.Delete(id, held[id]);
                    gone.Add(id);
                    return;
                }

                // A client that applied the delete drops an update, and one that got the other write's create first
                // would hold a second document.
                if (gone.Remove(id))
                {
                    await sends.Delete(id, held[id]);
                    await sends.Create(now);
                }
                else
                {
                    await sends.Update(now);
                }

                held[id] = now;
            });
        }
    }

    /// <summary>
    /// Runs <paramref name="correct"/> with each document of <paramref name="ids"/> another write noted, as reads serve
    /// it now, or <c>null</c> for one that is deleted, until no new note is found.
    /// </summary>
    /// <param name="document">The type of the documents.</param>
    /// <param name="ids">The ids the write sent.</param>
    /// <param name="correct">Sends one document.</param>
    /// <param name="began">As <see cref="OverlappingWrites.CorrectAsync"/> has it; 0 finds every note that is still kept.</param>
    public Task CorrectAsync(
        Type document, IReadOnlyCollection<string> ids, Func<string, object?, Task> correct, long? began = null)
    {
        var named = NamedBy(ids);
        return writes.CorrectAsync(named.Keys, async moved =>
        {
            foreach (var (id, now) in await ReadAsync(document, moved.Select(key => named[key])))
                await correct(id, now);
        }, began);
    }

    /// <summary>
    /// The documents of <paramref name="ids"/> another write noted since this scope began, as <see cref="CorrectAsync"/>
    /// gives them; none when they cannot be read. It reads nothing when no write overlapped.
    /// </summary>
    /// <returns>The documents, and the time <see cref="CorrectAsync"/> is to look from.</returns>
    public async Task<(IReadOnlyDictionary<string, object?> Moved, long Looked)> ReadMovedAsync(
        Type document, IReadOnlyCollection<string> ids)
    {
        var named = NamedBy(ids);
        var looked = writes.Start;
        var moved = writes.TakeMoved(named.Keys, ref looked);
        if (moved.Count == 0)
            return (new Dictionary<string, object?>(), looked);

        try
        {
            return (await ReadAsync(document, moved.Select(key => named[key])), looked);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "{Count} documents an overlapping write changed could not be read before they are sent", moved.Count);
            return (new Dictionary<string, object?>(), writes.Start);
        }
    }

    private async Task<IReadOnlyDictionary<string, object?>> ReadAsync(Type document, IEnumerable<string> ids)
    {
        var served = new Dictionary<string, object?>(StringComparer.Ordinal);
        await using var scope = TenantJobScope.Open(scopes, tenant.Context, Actor);
        foreach (var id in ids)
        {
            if (await Reads[document](scope.ServiceProvider, id) is (true, var now))
                served[id] = now;
        }

        return served;
    }

    private static async Task<(bool Known, object? Document)> ReadEntryAsync(IServiceProvider services, string id)
    {
        var entries = services.GetRequiredService<IEntryService>();

        // A reading that is not glucose is stored and not served, and a copy is served under the id of its group.
        return await entries.GetEntryByIdAsync(id, CancellationToken.None) is { } now
            ? (KeyOf(now.Id!) == KeyOf(id), now)
            : (await entries.GetUploadedEntryAsync(id, CancellationToken.None) is null, null);
    }

    /// <remarks>A status that only opened an override is stored as its span, which no id of a status finds.</remarks>
    private static async Task<(bool Known, object? Document)> ReadStatusAsync(IServiceProvider services, string id)
    {
        var statuses = services.GetRequiredService<IDeviceStatusService>();
        var now = await statuses.GetDeviceStatusByIdAsync(id, CancellationToken.None);
        return (now is not null || (await statuses.GetDeviceStatusTombstonesAsync(id, CancellationToken.None)).Count > 0, now);
    }

    private static Dictionary<Guid, string> NamedBy(IEnumerable<string> ids) =>
        ids.DistinctBy(KeyOf).ToDictionary(KeyOf);

    /// <summary>One key for the forms a document is asked for by: its uuid or legacy id, and the ObjectId that serves it.</summary>
    private static Guid KeyOf(string id) => RecordIdKey.ParseIdToGuid(MongoObjectId.Coerce(id));
}
