using System.Text.Json.Serialization;
using Nocturne.API.Services.Treatments;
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
using Nocturne.Core.Contracts.Multitenancy;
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
/// The types that were turned off at the last change and still hold records of the mode before it. When the mode itself
/// does not change and no records are stored twice, a confirmed change is about these alone.
/// </param>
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
    DateTime? DeletesFrom,
    int EditedRecords,
    long DeletedRecords,
    bool StoredTwice,
    bool RepairsStoredTwice,
    DateTime? ReadsFrom);

/// <summary>What became of a confirmed change.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GlookoModeChangeOutcome>))]
public enum GlookoModeChangeOutcome
{
    /// <summary>The records are deleted, and the next sync reads them in the mode the settings ask for.</summary>
    [JsonStringEnumMemberName("changed")] Changed,

    /// <summary>The settings ask for another mode than the person confirmed, or nothing waits. Nothing is deleted.</summary>
    [JsonStringEnumMemberName("not_waiting")] NotWaiting,

    /// <summary>The connector does not sync, so nothing would read the records again. Nothing is deleted.</summary>
    [JsonStringEnumMemberName("connector_off")] ConnectorOff,

    /// <summary>Glooko did not accept the sign-in. Nothing is deleted.</summary>
    [JsonStringEnumMemberName("sign_in_failed")] SignInFailed,

    /// <summary>A sync or a delete runs. Nothing is deleted.</summary>
    [JsonStringEnumMemberName("sync_running")] SyncRunning,

    /// <summary>The delete stopped. The mode in use goes on, and the change still waits.</summary>
    [JsonStringEnumMemberName("delete_failed")] DeleteFailed,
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
    IWriteBackSentRecords sent,
    V4TreatmentChanges upstream,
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
            return new GlookoModeStatus(waiting.Asked, inUse, false, [], null, 0, 0, false, false, state?.From);

        var changes = await records.PersonChangesAsync(RecordSelector.ForSource(Registration.DataSourceId, change.Part), ct);
        return new GlookoModeStatus(
            waiting.Asked, inUse, waiting.OtherMode || waiting.TurnedOn.Count > 0,
            [.. waiting.TurnedOn.Select(GlookoModeKinds.TypeOf)],
            change.Part.From, changes.Edited.Count, changes.Deleted,
            StoredTwice: waiting.Twice.Count > 0,
            RepairsStoredTwice: waiting.Twice.Count > 0 && (change.Part.From is not { } from || waiting.Twice.Min() >= from),
            state?.From);
    }

    /// <inheritdoc />
    public async Task<GlookoModeChangeOutcome> ConfirmAsync(GlookoReadMode mode, CancellationToken ct)
    {
        var configuration = await settings.LoadForTenantAsync(ct);
        if (!configuration.Enabled)
            return GlookoModeChangeOutcome.ConnectorOff;
        if (configuration.ReadMode() != mode || (await WaitingAsync(configuration, await StateAsync(ct), ct)).Change is not { } change)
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

        var (part, state) = change;
        var selector = RecordSelector.ForSource(Registration.DataSourceId, part);
        var edited = (await records.PersonChangesAsync(selector, ct)).Edited
            .Select(V4TreatmentChanges.RowOf).OfType<V4TreatmentChanges.Row>().ToList();
        var sentRows = await sent.GetSentRowsAsync([.. edited.Select(row => row.Id)], ct);

        // Only SSV2 keeps cursors, which would skip the history that is read again.
        var result = await dataSources.DeleteConnectorPartAsync(
            Registration.ConnectorId, part,
            state.Mode is GlookoReadMode.Ssv2 ? ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor : ConnectorStateSlots.Resume,
            () => configurations.SetVendorStateAsync(
                Registration.ConnectorName, ConnectorVendorStateKeys.ReadMode, state.ToJson(), CancellationToken.None),
            ct);
        if (!result.Success)
            return result.ErrorCode is DataSourceDeleteError.SyncRunning
                ? GlookoModeChangeOutcome.SyncRunning
                : GlookoModeChangeOutcome.DeleteFailed;

        // An edit went to Nightscout under the id of the deleted row. Left there, a pull would store it beside the record
        // that is read again.
        var gone = edited.Where(row => sentRows.Contains(row.Id)).ToList();
        if (gone.Count > 0)
            await upstream.SendTakenBackAsync(gone);

        logger.LogInformation("Glooko is read in the mode {Mode} from now on", state.Mode);
        return GlookoModeChangeOutcome.Changed;
    }

    private async Task<GlookoReadState?> StateAsync(CancellationToken ct) =>
        GlookoReadState.Read(await configurations.GetVendorStateAsync(
            Registration.ConnectorName, ConnectorVendorStateKeys.ReadMode, ct));

    /// <summary>What a person can confirm.</summary>
    /// <param name="Asked">The mode of the settings.</param>
    /// <param name="OtherMode">Whether that is another mode than the stored records are of.</param>
    /// <param name="TurnedOn">The kinds that are turned on since the last change and hold records from before it.</param>
    /// <param name="Twice">The days with records of two modes.</param>
    /// <param name="Change">What is deleted and the state after it, or null when there is nothing to confirm.</param>
    private sealed record Waiting(
        GlookoReadMode Asked, bool OtherMode, IReadOnlyList<Type> TurnedOn, IReadOnlySet<DateTime> Twice,
        (SourcePart Part, GlookoReadState State)? Change);

    private async Task<Waiting> WaitingAsync(GlookoConnectorConfiguration configuration, GlookoReadState? state, CancellationToken ct)
    {
        var asked = configuration.ReadMode();
        var otherMode = state is not null && state.Mode != asked
            && await dataSources.ConnectorHoldsDataAsync(Registration.ConnectorId, ct);
        var twice = await DaysStoredTwiceAsync(state, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        IReadOnlyList<string> staying = asked is GlookoReadMode.V2
            ? [.. (await carbIntakes.GetKeyedCarbsAsync(Registration.DataSourceId, ct))
                .Where(GlookoV4TreatmentMapper.StaysInV2).Select(row => row.LegacyId)]
            : [];
        var turnedOn = state?.Mode == asked ? await TurnedOnAsync(configuration, state, now, staying, ct) : [];

        (SourcePart, GlookoReadState)? change = otherMode || twice.Count > 0
            ? GlookoModeKinds.Change(configuration, now, staying)
            : turnedOn.Count > 0 ? GlookoModeKinds.TurnOn(state!, turnedOn, now, staying) : null;
        return new Waiting(asked, otherMode, turnedOn, twice, change);
    }

    private async Task<IReadOnlyList<Type>> TurnedOnAsync(
        GlookoConnectorConfiguration configuration, GlookoReadState state, DateTime now, IReadOnlyList<string> staying, CancellationToken ct)
    {
        var held = new List<Type>();
        foreach (var (kind, before) in GlookoModeKinds.TurnedOnSince(configuration, state))
        {
            var (part, _) = GlookoModeKinds.TurnOn(state, [kind], now, staying);
            var oldest = kind == typeof(ConnectorFoodEntry)
                ? (await foodEntries.DescribeSourceAsync(Registration.DataSourceId, part.From, now, ct))?.Oldest
                : await records.OldestAsync(RecordSelector.ForSource(Registration.DataSourceId, part), kind, ct);
            if (oldest < before)
                held.Add(kind);
        }

        return held;
    }

    /// <summary>
    /// The days on which two modes stored records of one kind. The days a change split between two modes are not among
    /// them: each mode stored its own part of those.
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

        foreach (var split in (state?.NotBefore?.Values ?? []).Select(at => at.Date).ToHashSet())
            twice.Remove(split);
        return twice;
    }
}
