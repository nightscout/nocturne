using System.Runtime.Serialization;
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
/// <param name="OnlyTurnedOn">Whether a confirmed change is about <paramref name="TurnedOn"/> alone.</param>
/// <param name="DeleteStopped">Whether a confirmed change stopped before it was complete, so records are missing.</param>
/// <param name="Importing">Whether no full read has succeeded since the last change, so records can be missing.</param>
/// <param name="DeletesFrom">From when on a change deletes records and reads them again, or null for all dates.</param>
/// <param name="EditedRecords">How many of those records a person changed, at least. They go back to what Glooko has.</param>
/// <param name="DeletedRecords">How many of those records a person deleted, at least. They come back.</param>
/// <param name="StoredTwice">Whether records of two modes are stored for the same days.</param>
/// <param name="RepairsStoredTwice">Whether deleting and reading again repairs all of those days.</param>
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
    long EditedRecords,
    long DeletedRecords,
    bool StoredTwice,
    bool RepairsStoredTwice,
    DateTime? ReadsFrom);

/// <summary>What became of a confirmed change.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GlookoModeChangeOutcome>))]
public enum GlookoModeChangeOutcome
{
    /// <summary>The records are deleted, and the next sync reads them in the mode the settings ask for.</summary>
    [EnumMember(Value = "changed"), JsonStringEnumMemberName("changed")]
    Changed,

    /// <summary>The settings ask for another mode than the person confirmed, or nothing waits. Nothing is deleted.</summary>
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
    /// <param name="useV3Api">The setting to describe a change to, or null for the stored one.</param>
    /// <param name="useSsv2Sync">As <paramref name="useV3Api"/>.</param>
    /// <param name="ct">Cancels the reads.</param>
    Task<GlookoModeStatus> DescribeAsync(bool? useV3Api, bool? useSsv2Sync, CancellationToken ct);

    /// <summary>
    /// Deletes what the mode of the settings reads again and has the connector read in it. The sign-in is tried first, so
    /// a refused one does not cost the records.
    /// </summary>
    /// <param name="mode">The mode the person was asked about.</param>
    /// <param name="ct">Cancels what comes before the delete.</param>
    Task<GlookoModeChangeOutcome> ConfirmAsync(GlookoReadMode mode, CancellationToken ct);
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
    ISystemEventRepository alarms,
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
    public async Task<GlookoModeStatus> DescribeAsync(bool? useV3Api, bool? useSsv2Sync, CancellationToken ct)
    {
        var configuration = await settings.LoadForTenantAsync(ct);
        var state = await StateAsync(ct);
        var inUse = state?.Mode ?? configuration.ReadMode();
        configuration.UseV3Api = useV3Api ?? configuration.UseV3Api;
        configuration.UseSsv2Sync = useSsv2Sync ?? configuration.UseSsv2Sync;

        var waiting = await WaitingAsync(configuration, state, ct);
        if (waiting.Change is not { } change)
            return new GlookoModeStatus(
                waiting.Asked, inUse, false, [], false, false, state?.Importing == true, null, 0, 0, false, false, state?.From);

        var changes = await records.PersonChangesAsync(RecordSelector.ForSource(Registration.DataSourceId, change.Part), ct);
        return new GlookoModeStatus(
            waiting.Asked, inUse, waiting.OtherMode || waiting.TurnedOn.Count > 0 || state?.DeleteStopped == true,
            [.. waiting.TurnedOn.Select(GlookoModeKinds.TypeOf)], waiting.OnlyTurnedOn,
            state?.DeleteStopped == true, state?.Importing == true,
            change.Part.From, changes.Edited, changes.Deleted,
            StoredTwice: waiting.Twice.Count > 0,
            RepairsStoredTwice: waiting.Twice.Count > 0 && (change.Part.From is not { } from || waiting.Twice.Min() >= from),
            state?.From);
    }

    /// <inheritdoc />
    public async Task<GlookoModeChangeOutcome> ConfirmAsync(GlookoReadMode mode, CancellationToken ct)
    {
        IReadOnlyList<IV4Record> sentRows = [];
        GlookoModeChangeOutcome outcome;
        // The row that a sync of this connector holds on any instance. What is read under it stays true until the delete.
        var (hold, busy) = await JobRowHold.TryAsync(
            ledger, "glooko-mode-change", $"connector:{Registration.ConnectorId}", tenant.TenantId, clock,
            (trouble, error) => logger.LogWarning(error, "The hold of the Glooko sync had a fault: {Trouble}", trouble), ct);
        if (busy)
            return GlookoModeChangeOutcome.SyncRunning;
        await using (hold)
            (outcome, sentRows) = await ChangeAsync(mode, ct);

        // Not under the hold: a slow Nightscout must not keep the import waiting.
        await TakeBackAsync(sentRows);
        return outcome;
    }

    /// <returns>The outcome, and the records Nightscout holds that a delete, whole or stopped, was to take.</returns>
    private async Task<(GlookoModeChangeOutcome Outcome, IReadOnlyList<IV4Record> Sent)> ChangeAsync(
        GlookoReadMode mode, CancellationToken ct)
    {
        var configuration = await settings.LoadForTenantAsync(ct);
        if (!configuration.Enabled)
            return (GlookoModeChangeOutcome.ConnectorOff, []);
        var inUse = await StateAsync(ct) ?? new GlookoReadState(configuration.ReadMode());
        if (configuration.ReadMode() != mode || (await WaitingAsync(configuration, inUse, ct)).Change is not { } change)
            return (GlookoModeChangeOutcome.NotWaiting, []);

        using (ConnectorCall.Enter(tenant.TenantId, configuration))
        using (PrivateAddressPermit.Enter(configuration.ApprovedOrigins))
        {
            var signIn = await verifiers.OfType<GlookoCredentialVerifier>().Single().VerifyAsync(configuration, ct);
            if (!signIn.Success)
            {
                logger.LogInformation("The Glooko mode stays as it is, since the sign-in failed: {Reason}", signIn.Reason);
                return (GlookoModeChangeOutcome.SignInFailed, []);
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
            starting: () => StoreAsync(inUse with { DeleteStopped = true }),
            deleted: () => StoreAsync(state),
            ct);
        if (result.ErrorCode is DataSourceDeleteError.SyncRunning)
            return (GlookoModeChangeOutcome.SyncRunning, []);

        if (result.Success)
            logger.LogInformation("Glooko is read in the mode {Mode} from now on", state.Mode);
        return (
            result.Success ? GlookoModeChangeOutcome.Changed : GlookoModeChangeOutcome.DeleteFailed,
            [.. written.Where(row => sentRows.Contains(row.Id))]);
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
    /// <param name="OnlyTurnedOn">Whether the change is about these alone.</param>
    /// <param name="Twice">The days with records of two modes.</param>
    /// <param name="Change">What is deleted and the state after it, or null when there is nothing to confirm.</param>
    private sealed record Waiting(
        GlookoReadMode Asked, bool OtherMode, IReadOnlyList<Type> TurnedOn, bool OnlyTurnedOn, IReadOnlySet<DateTime> Twice,
        (SourcePart Part, GlookoReadState State)? Change);

    private async Task<Waiting> WaitingAsync(GlookoConnectorConfiguration configuration, GlookoReadState? state, CancellationToken ct)
    {
        var asked = configuration.ReadMode();
        var stopped = state?.DeleteStopped == true;
        var otherMode = state is not null && state.Mode != asked
            && (stopped || await dataSources.ConnectorHoldsDataAsync(Registration.ConnectorId, ct));
        var twice = await DaysStoredTwiceAsync(state, ct);
        var turnedOn = state?.Mode == asked ? GlookoModeKinds.TurnedOnSince(configuration, state) : [];
        var whole = otherMode || stopped || twice.Count > 0;
        if (!whole && turnedOn.Count == 0)
            return new Waiting(asked, false, turnedOn, false, twice, null);

        var now = clock.GetUtcNow().UtcDateTime;
        IReadOnlyList<string> staying = asked is GlookoReadMode.V2
            ? [.. (await carbIntakes.GetKeyedCarbsAsync(Registration.DataSourceId, ct))
                .Where(GlookoV4TreatmentMapper.StaysInV2).Select(row => row.LegacyId)]
            : [];
        var change = whole
            ? GlookoModeKinds.Change(
                configuration, now, staying, state, await HeldAsync(GlookoModeKinds.NotRead(configuration), now, ct),
                (await alarms.GetSystemEventsAsync(
                        to: now.ToMills(), source: Registration.DataSourceId, count: 1, cancellationToken: ct))
                    .FirstOrDefault())
            : GlookoModeKinds.TurnOn(state!, turnedOn, now, staying);
        return new Waiting(asked, otherMode, turnedOn, !whole, twice, change);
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
    /// The days on which two modes stored records of one kind, without those a change split between two modes
    /// (<see cref="GlookoReadState.SplitDays"/>): each mode stored its own part of these.
    /// </summary>
    private async Task<HashSet<DateTime>> DaysStoredTwiceAsync(GlookoReadState? state, CancellationToken ct)
    {
        var twice = new HashSet<DateTime>();
        foreach (var (kind, modes) in GlookoModeKinds.WithShownMode)
        {
            var seen = new HashSet<DateTime>();
            foreach (var prefixes in modes)
            {
                var days = new HashSet<DateTime>();
                foreach (var prefix in prefixes)
                    days.UnionWith(await records.DaysOfIdsAsync(Registration.DataSourceId, kind, prefix, ct));
                twice.UnionWith(days.Intersect(seen));
                seen.UnionWith(days);
            }
        }

        twice.ExceptWith(state?.SplitDays ?? []);
        return twice;
    }
}
