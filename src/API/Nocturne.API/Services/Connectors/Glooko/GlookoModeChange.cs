using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Jobs;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Services.Connectors.Glooko;

/// <summary>How Glooko is read, and what a change of it does to the stored records.</summary>
/// <param name="Asked">The mode the settings ask for.</param>
/// <param name="InUse">The mode the syncs read in, which goes on until a change is confirmed.</param>
/// <param name="NeedsConfirmation">Whether the mode the settings ask for, or a type that is turned on now, waits for a person.</param>
/// <param name="TurnedOn">
/// The types that were turned off at the last change, when they held records of the mode before it, and are on now.
/// </param>
/// <param name="OnlyTurnedOn">Whether a confirmed change is about types of <paramref name="TurnedOn"/> alone.</param>
/// <param name="DeleteStopped">
/// Whether a confirmed change stopped before it was complete, so records are missing. Nothing waits for a confirmation
/// while the types it was about are off.
/// </param>
/// <param name="Importing">Whether no full read has succeeded since the last change, so records can be missing.</param>
/// <param name="DeletesFrom">From when on a change deletes records and reads them again, or null for all dates.</param>
/// <param name="DeletesTypes">The types whose records a change deletes. A confirmation names them, and deletes no others.</param>
/// <param name="EditedRecords">How many of those records a person changed, at least. They go back to what Glooko has.</param>
/// <param name="DeletedRecords">How many of those records a person deleted, at least. They come back.</param>
/// <param name="MealsWithFood">
/// How many of the meals a change deletes have food that it does not read again. The food stays with a meal that comes back
/// with the same time and carbs, and is lost with any other.
/// </param>
/// <param name="StoredTwice">Whether records of two modes are stored for the same days.</param>
/// <param name="RepairsStoredTwice">
/// Whether deleting and reading again repairs all of those days. When it does not, it is not offered: it would delete the
/// doses each time and leave days that are stored twice.
/// </param>
/// <param name="NotImportedTwice">The types stored twice that the settings do not import, so their records stay.</param>
/// <param name="TwiceBeforeImport">Whether some of those days are from before what the mode reads again, so their records stay.</param>
/// <param name="RepairedTwice">The types stored twice that the change which waits repairs, days from before its import aside.</param>
/// <param name="ReadsFrom">
/// Where the records of the mode in use start, when older ones of another mode stayed. No sync reads from before it.
/// </param>
public sealed record GlookoModeStatus(
    [property: JsonConverter(typeof(JsonStringEnumConverter<GlookoReadMode>))] GlookoReadMode Asked,
    [property: JsonConverter(typeof(JsonStringEnumConverter<GlookoReadMode>))] GlookoReadMode InUse,
    bool NeedsConfirmation,
    IReadOnlyList<SyncDataType> TurnedOn,
    bool OnlyTurnedOn,
    bool DeleteStopped,
    bool Importing,
    DateTime? DeletesFrom,
    IReadOnlyList<SyncDataType> DeletesTypes,
    long EditedRecords,
    long DeletedRecords,
    int MealsWithFood,
    bool StoredTwice,
    bool RepairsStoredTwice,
    IReadOnlyList<SyncDataType> NotImportedTwice,
    bool TwiceBeforeImport,
    IReadOnlyList<SyncDataType> RepairedTwice,
    DateTime? ReadsFrom);

/// <summary>What became of a confirmed change.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GlookoModeChangeOutcome>))]
public enum GlookoModeChangeOutcome
{
    /// <summary>The records are deleted, and the next sync reads them in the mode the settings ask for.</summary>
    [EnumMember(Value = "changed"), JsonStringEnumMemberName("changed")]
    Changed,

    /// <summary>
    /// The settings ask for another mode than the person confirmed or the change deletes other types, or nothing waits.
    /// Nothing is deleted.
    /// </summary>
    [EnumMember(Value = "not_waiting"), JsonStringEnumMemberName("not_waiting")]
    NotWaiting,

    /// <summary>The connector does not sync, so nothing would read the records again. Nothing is deleted.</summary>
    [EnumMember(Value = "connector_off"), JsonStringEnumMemberName("connector_off")]
    ConnectorOff,

    /// <summary>Glooko did not accept the sign-in. Nothing is deleted.</summary>
    [EnumMember(Value = "sign_in_failed"), JsonStringEnumMemberName("sign_in_failed")]
    SignInFailed,

    /// <summary>A sync or a delete runs. Nothing is deleted.</summary>
    [EnumMember(Value = "sync_running"), JsonStringEnumMemberName("sync_running")]
    SyncRunning,

    /// <summary>The delete stopped. The mode in use goes on, and the change still waits.</summary>
    [EnumMember(Value = "delete_failed"), JsonStringEnumMemberName("delete_failed")]
    DeleteFailed,
}

/// <summary>The sync mode of the tenant's Glooko connector.</summary>
public interface IGlookoModeChange
{
    /// <summary>The mode in use, and what a change to the mode of the settings does.</summary>
    /// <param name="unsaved">The switches to describe a change to, by the name of the setting, over the stored ones, or null for these alone.</param>
    /// <param name="ct">Cancels the reads.</param>
    Task<GlookoModeStatus> DescribeAsync(IReadOnlyDictionary<string, bool>? unsaved, CancellationToken ct);

    /// <summary>
    /// Deletes what the mode of the settings reads again and has the connector read in it. The sign-in is tried first, so
    /// a refused one does not cost the records.
    /// </summary>
    /// <param name="mode">The mode the person was asked about.</param>
    /// <param name="types">The types the person was asked about, <see cref="GlookoModeStatus.DeletesTypes"/>.</param>
    /// <param name="ct">Cancels what comes before the delete.</param>
    Task<GlookoModeChangeOutcome> ConfirmAsync(GlookoReadMode mode, IReadOnlyCollection<SyncDataType> types, CancellationToken ct);
}

/// <inheritdoc cref="IGlookoModeChange"/>
/// <remarks>
/// Changes the mode Glooko is read in. Each mode stores the same record under another id, so a change deletes what the
/// new mode reads again (<see cref="GlookoModeKinds"/>) before a sync reads it.
/// </remarks>
internal sealed class GlookoModeChange(
    ConnectorConfigurationLoader<GlookoConnectorConfiguration> settings,
    IEnumerable<IConnectorCredentialVerifier> verifiers,
    IConnectorConfigurationRepository configurations,
    IDataSourceService dataSources,
    ISourceOwnedDataReader records,
    IConnectorFoodEntryRepository foodEntries,
    ICarbIntakeRepository carbIntakes,
    IWriteBackSentRecords sent,
    ITreatmentService treatments,
    IJobLedger ledger,
    ITenantAccessor tenant,
    TimeProvider clock,
    ILogger<GlookoModeChange> logger) : IGlookoModeChange
{
    private static readonly ConnectorRegistrationAttribute Registration =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoConnectorConfiguration));

    /// <inheritdoc />
    public async Task<GlookoModeStatus> DescribeAsync(IReadOnlyDictionary<string, bool>? unsaved, CancellationToken ct)
    {
        var configuration = await settings.LoadForTenantAsync(ct);
        var state = await StateAsync(ct);
        var inUse = state?.Mode ?? configuration.ReadMode();
        if (unsaved is not null)
            ConnectorConfigurationBinder.ApplyJsonToConfig(JsonSerializer.SerializeToDocument(unsaved), configuration);

        var waiting = await WaitingAsync(configuration, state, ct);
        var twice = waiting.Twice;
        var changes = waiting.Change is { } change
            ? await records.PersonChangesAsync(RecordSelector.ForSource(Registration.DataSourceId, change.Part), ct)
            : new PersonChanges(0, 0);
        var mealsWithFood = waiting.Change is { } deletes
            ? await records.MealsWithOtherFoodAsync(Registration.DataSourceId, deletes.Part, withDeleted: waiting.Stopped, ct) : 0;
        return new GlookoModeStatus(
            waiting.Asked, inUse, waiting.OtherMode || waiting.TurnedOn.Count > 0 || (waiting.Stopped && waiting.Change is not null),
            TypesOf(waiting.TurnedOn), waiting.OnlyTurnedOn,
            waiting.Stopped, state?.Importing == true,
            waiting.Change?.Part.From, TypesOf(waiting.Change?.Part.Kinds.Keys ?? []), changes.Edited, changes.Deleted,
            mealsWithFood,
            twice.Days.Count > 0, twice.Repaired && (waiting.Change is not { } repair || twice.Days.Keys.All(repair.Part.Kinds.ContainsKey)), TypesOf(twice.NotImported), twice.BeforeImport,
            TypesOf(waiting.Change is { } reading ? twice.RepairedBy(reading.Part) : []), state?.From);
    }

    private static IReadOnlyList<SyncDataType> TypesOf(IEnumerable<Type> kinds) =>
        [.. kinds.Select(GlookoModeKinds.TypeOf).Distinct().Order()];

    /// <inheritdoc />
    public async Task<GlookoModeChangeOutcome> ConfirmAsync(
        GlookoReadMode mode, IReadOnlyCollection<SyncDataType> types, CancellationToken ct)
    {
        // The row that a sync of this connector holds on any instance. What is read under it stays true until the delete.
        var (hold, busy) = await JobRowHold.TryAsync(
            ledger, "glooko-mode-change", $"connector:{Registration.ConnectorId}", tenant.TenantId, clock,
            (trouble, error) => logger.LogWarning(error, "The hold of the Glooko sync had a fault: {Trouble}", trouble), ct);
        if (busy)
            return GlookoModeChangeOutcome.SyncRunning;
        await using (hold)
            return await ChangeAsync(mode, types, ct);
    }

    private async Task<GlookoModeChangeOutcome> ChangeAsync(
        GlookoReadMode mode, IReadOnlyCollection<SyncDataType> types, CancellationToken ct)
    {
        var configuration = await settings.LoadForTenantAsync(ct);
        if (!configuration.Enabled)
            return GlookoModeChangeOutcome.ConnectorOff;
        var inUse = await StateAsync(ct) ?? new GlookoReadState(configuration.ReadMode());
        var waiting = await WaitingAsync(configuration, inUse, ct);
        if (configuration.ReadMode() != mode || waiting.Change is not { } change
            || !TypesOf(change.Part.Kinds.Keys).ToHashSet().SetEquals(types))
            return GlookoModeChangeOutcome.NotWaiting;

        using (ConnectorCall.Enter(tenant.TenantId, configuration))
        using (PrivateAddressPermit.Enter(configuration.ApprovedOrigins))
        {
            var signIn = await verifiers.OfType<GlookoCredentialVerifier>().Single().VerifyAsync(configuration, ct);
            if (!signIn.Success)
            {
                logger.LogInformation("The Glooko mode stays as it is, since the sign-in failed: {Reason}", signIn.Reason);
                return GlookoModeChangeOutcome.SignInFailed;
            }
        }

        // A record of the last day goes to Nightscout again once it is read again. An older one does not, and a pull of it
        // is a copy of the same dose from another source, unless a person changed it here.
        var (part, state) = change;
        var written = (await records.WrittenBackAsync(
                RecordSelector.ForSource(Registration.DataSourceId, part), clock.GetUtcNow().UtcDateTime.AddDays(-1), ct))
            .OfType<IV4Record>().ToList();
        var sentRows = await SentAsync(written, ct);

        // Only SSV2 keeps cursors, which would skip the records that are read again, also in the mode in use when the
        // delete stops.
        var result = await dataSources.DeleteConnectorPartAsync(
            Registration.ConnectorId, part,
            state.Mode is GlookoReadMode.Ssv2 || inUse.Mode is GlookoReadMode.Ssv2
                ? ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor : ConnectorStateSlots.Resume,
            starting: () => StoreAsync(inUse with
            {
                DeleteStopped = true,
                // What stopped before an import of other kinds is still missing.
                StoppedKinds = [.. part.Kinds.Keys.Select(kind => kind.Name)
                    .Union(waiting.OnlyTurnedOn ? inUse.StoppedKinds ?? [] : [])],
            }),
            releasing: () => TakeBackAsync([.. written.Where(row => sentRows.Contains(row.Id))]),
            deleted: () => StoreAsync(state),
            ct);
        if (result.ErrorCode is DataSourceDeleteError.SyncRunning)
            return GlookoModeChangeOutcome.SyncRunning;

        if (result.Success)
            logger.LogInformation("Glooko is read in the mode {Mode} from now on", state.Mode);
        return result.Success ? GlookoModeChangeOutcome.Changed : GlookoModeChangeOutcome.DeleteFailed;
    }

    /// <summary>
    /// Takes back at Nightscout those of <paramref name="rows"/> that are deleted now, also when the delete stopped: it was
    /// sent under the id of the deleted row, and a pull would store it beside the record that is read again.
    /// </summary>
    private async Task TakeBackAsync(IReadOnlyList<IV4Record> rows)
    {
        if (rows.Count == 0)
            return;

        try
        {
            var left = await SentAsync(rows, CancellationToken.None);
            var gone = rows.Where(row => !left.Contains(row.Id)).ToList();
            if (gone.Count > 0)
                await treatments.SendDeletedByConnectorAsync(gone);
        }
        catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
        {
            logger.LogError(ex, "{Count} records that Nightscout holds may not have been taken back there", rows.Count);
        }
    }

    private Task<IReadOnlySet<Guid>> SentAsync(IReadOnlyList<IV4Record> rows, CancellationToken ct) =>
        sent.GetSentRowsAsync([.. rows.Select(row => row.Id)], ct);

    private Task StoreAsync(GlookoReadState state) => configurations.SetVendorStateAsync(
        Registration.ConnectorName, ConnectorVendorStateKeys.ReadMode, state.ToJson(), CancellationToken.None);

    private async Task<GlookoReadState?> StateAsync(CancellationToken ct) =>
        GlookoReadState.Read(await configurations.GetVendorStateAsync(
            Registration.ConnectorName, ConnectorVendorStateKeys.ReadMode, ct));

    /// <summary>What a person can confirm.</summary>
    /// <param name="Asked">The mode of the settings.</param>
    /// <param name="OtherMode">Whether that is another mode than the stored records are of.</param>
    /// <param name="TurnedOn">The kinds that are turned on since the last change, which left records of theirs.</param>
    /// <param name="OnlyTurnedOn">Whether the change is about some of these alone.</param>
    /// <param name="Stopped">Whether a change stopped before it was complete. It is offered again once its types are on.</param>
    /// <param name="Twice">What two modes stored on the same days.</param>
    /// <param name="Change">What is deleted and the state after it, or null when there is nothing to confirm.</param>
    private sealed record Waiting(
        GlookoReadMode Asked, bool OtherMode, IReadOnlyList<Type> TurnedOn, bool OnlyTurnedOn, bool Stopped, StoredTwice Twice,
        (SourcePart Part, GlookoReadState State)? Change);

    /// <summary>What two modes stored on the same days, and what of it stays when the mode of the settings reads again.</summary>
    /// <param name="Days">By kind, the days.</param>
    /// <param name="ReadAgain">What the mode of the settings reads again.</param>
    private sealed record StoredTwice(IReadOnlyDictionary<Type, HashSet<DateTime>> Days, SourcePart ReadAgain)
    {
        /// <summary>The kinds the settings do not read.</summary>
        public IEnumerable<Type> NotImported => Days.Keys.Where(kind => !ReadAgain.Kinds.ContainsKey(kind));

        /// <summary>Whether some of the days are from before what the mode reads again.</summary>
        public bool BeforeImport => ReadAgain.From is { } from && Days.Values.Any(days => days.Min() < from);

        public bool Repaired => Days.Count > 0 && !NotImported.Any() && !BeforeImport;

        /// <summary>The kinds that a delete of <paramref name="part"/> repairs, on the days that are in it.</summary>
        public IEnumerable<Type> RepairedBy(SourcePart part) => Days
            .Where(twice => part.Kinds.ContainsKey(twice.Key) && (part.From is not { } from || twice.Value.Max() >= from))
            .Select(twice => twice.Key);
    }

    private async Task<Waiting> WaitingAsync(GlookoConnectorConfiguration configuration, GlookoReadState? state, CancellationToken ct)
    {
        var asked = configuration.ReadMode();
        var stopped = state?.DeleteStopped == true;
        var otherMode = state is not null && state.Mode != asked
            && (stopped || await dataSources.ConnectorHoldsDataAsync(Registration.ConnectorId, ct));
        var days = await DaysStoredTwiceAsync(state, ct);
        var turnedOn = state?.Mode == asked ? GlookoModeKinds.TurnedOnSince(configuration, state) : [];
        var stoppedImport = stopped && !otherMode ? GlookoModeKinds.StoppedImport(state!, turnedOn) : null;
        // The types it was about are off, so nothing reads their records again until they are on.
        var stoppedIsOff = stoppedImport is { Count: 0 };
        if (stoppedIsOff)
            stoppedImport = null;
        if (!otherMode && (!stopped || stoppedIsOff) && days.Count == 0 && turnedOn.Count == 0)
            return new Waiting(asked, false, turnedOn, false, stopped, new(days, new(null, new Dictionary<Type, KeptIds>())), null);

        var now = clock.GetUtcNow().UtcDateTime;
        IReadOnlyList<string> staying = asked is GlookoReadMode.V2
            ? [.. (await carbIntakes.GetKeyedCarbsAsync(Registration.DataSourceId, ct))
                .Where(GlookoV4TreatmentMapper.StaysInV2).Select(row => row.LegacyId)]
            : [];
        var readAgain = GlookoModeKinds.Change(
            configuration, now, staying, state, await HeldAsync(GlookoModeKinds.NotRead(configuration), now, ct));
        var twice = new StoredTwice(days, readAgain.Part);

        // The last change left the turned-on kinds and read the others again, so when only some of those it left are
        // stored twice, their import ends that.
        var repairsOthers = twice.Repaired && !days.Keys.All(turnedOn.Contains);
        if (otherMode || (stopped && !stoppedIsOff && stoppedImport is null)
            || (repairsOthers && (stoppedImport is null || state!.StoppedKinds is null)))
            return new Waiting(asked, otherMode, turnedOn, false, stopped, twice, readAgain);
        var import = stoppedImport ?? turnedOn;
        return new Waiting(
            asked, false, turnedOn, import.Count > 0, stopped, twice,
            import.Count > 0 ? GlookoModeKinds.TurnOn(configuration, state!, import, now, staying) : null);
    }

    /// <summary>Those of <paramref name="kinds"/> that the connector holds records of.</summary>
    private async Task<IReadOnlySet<Type>> HeldAsync(IReadOnlyList<Type> kinds, DateTime now, CancellationToken ct)
    {
        var held = new HashSet<Type>();
        foreach (var kind in kinds)
        {
            var part = new SourcePart(null, new Dictionary<Type, KeptIds> { [kind] = KeptIds.None });
            if (kind == typeof(ConnectorFoodEntry)
                ? await foodEntries.DescribeSourceAsync(Registration.DataSourceId, null, now, ct) is not null
                : await records.HoldsAsync(RecordSelector.ForSource(Registration.DataSourceId, part), kind, ct))
                held.Add(kind);
        }

        return held;
    }

    /// <summary>
    /// By kind, the days on which two modes stored records of it, without those a change split between two modes
    /// (<see cref="GlookoReadState.SplitDays"/>): each mode stored its own part of these.
    /// </summary>
    private async Task<IReadOnlyDictionary<Type, HashSet<DateTime>>> DaysStoredTwiceAsync(GlookoReadState? state, CancellationToken ct)
    {
        var twice = new Dictionary<Type, HashSet<DateTime>>();
        foreach (var (kind, modes) in GlookoModeKinds.WithShownMode)
        {
            var (seen, both) = (new HashSet<DateTime>(), new HashSet<DateTime>());
            foreach (var prefixes in modes)
            {
                var days = new HashSet<DateTime>();
                foreach (var prefix in prefixes)
                    days.UnionWith(await records.DaysOfIdsAsync(Registration.DataSourceId, kind, prefix, ct));
                both.UnionWith(days.Intersect(seen));
                seen.UnionWith(days);
            }

            both.ExceptWith(state?.SplitDays ?? []);
            if (both.Count > 0)
                twice[kind] = both;
        }

        return twice;
    }
}
