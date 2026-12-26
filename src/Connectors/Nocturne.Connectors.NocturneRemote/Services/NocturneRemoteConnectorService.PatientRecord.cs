using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote.Services;

public partial class NocturneRemoteConnectorService
{
    internal const string CopiedInsulinsKey = "copiedPatientInsulins";
    internal const string CopiedDevicesKey = "copiedPatientDevices";
    internal const string UnfinishedDevicesKey = "unfinishedPatientDevices";

    /// <summary>
    ///     The types copied before every other but glucose. A reading waits only for the devices, and only when it
    ///     names a new one (<see cref="NamesANewDevice"/>).
    /// </summary>
    private static readonly IReadOnlySet<SyncDataType> PatientRecordTypes = new HashSet<SyncDataType>
    {
        SyncDataType.PatientInsulins, SyncDataType.PatientDevices,
    };

    /// <summary>The types whose publish adds an insulin a dose names and the tenant does not have.</summary>
    private static readonly IReadOnlySet<SyncDataType> AddInsulins = new HashSet<SyncDataType>
    {
        SyncDataType.Boluses, SyncDataType.BasalInjections,
    };

    /// <summary>The types whose records refer to a patient insulin.</summary>
    private static readonly IReadOnlySet<SyncDataType> ReferToInsulins = new HashSet<SyncDataType>
    {
        SyncDataType.Boluses, SyncDataType.BasalInjections, SyncDataType.TempBasals,
    };

    /// <summary>The types whose records refer to a patient device.</summary>
    private static readonly IReadOnlySet<SyncDataType> ReferToDevices = new HashSet<SyncDataType>
    {
        SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.BasalInjections, SyncDataType.TempBasals,
        SyncDataType.DeviceEvents,
    };

    /// <summary>
    ///     The remote's devices an earlier sync copied, or null when a reading waits for none, since the tenant copies
    ///     no devices.
    /// </summary>
    private HashSet<Guid>? _knownDevices = [];

    /// <summary>Has the readings of the run refer to the device copies of earlier syncs, from the store alone.</summary>
    private async Task UseKnownDevicesAsync(IReadOnlySet<SyncDataType> activeTypes, CancellationToken ct)
    {
        _links = PatientLinks.None;
        _knownDevices = [];
        if (!activeTypes.Contains(SyncDataType.Glucose) || Publisher is not { IsAvailable: true } publisher)
            return;

        await ReadStateBestEffortAsync(
            "read which devices were copied", false,
            async () =>
            {
                // No list is not an empty one: the tenant can hold copies that a connector removed since has made.
                var copied = await VendorStateAsync<List<Guid>>(CopiedDevicesKey, ct);
                var refused = await VendorStateAsync<List<string>>(ConnectorTypesNotPermitted.VendorStateKey, ct) ?? [];
                if (copied is { Count: > 0 }
                    && await publisher.Device.MirrorPatientDevicesAsync([], copied, [], ConnectorSource, ct) is { } devices)
                {
                    _links = _links with { Devices = devices };
                    _knownDevices = [.. copied];
                }

                if (refused.Contains(nameof(SyncDataType.PatientDevices))
                    || (copied is { Count: 0 } && await publisher.Device.HasPatientDevicesAsync(ct)))
                    _knownDevices = null;
                return true;
            }, ct);
    }

    /// <summary>
    ///     Whether the record names a device of the remote that is to be copied and was not yet. Stored without its
    ///     copy, the reading could be given to the device it replaced.
    /// </summary>
    private bool NamesANewDevice(IV4Record record) =>
        record is IPatientDeviceLinked { PatientDeviceId: { } device } && _knownDevices?.Contains(device) == false;

    /// <summary>
    ///     Copies the remote's patient insulins, where a type of the run asks for them or refers to them, and answers
    ///     what the records refer to with the types this run has to leave alone.
    /// </summary>
    /// <remarks>
    ///     A tenant copies the insulins only while it has none, and the first dose stored adds one. So when the remote
    ///     does not say which insulins it has to a tenant with none, the doses wait for the sync in which it does.
    ///     They wait too while this run cannot tell which insulins are copies: a dose of a person's own insulin,
    ///     which no name links to, would add it a second time. Temp basals add no insulin and do not wait.
    /// </remarks>
    private async Task<(MirroredRows Insulins, IReadOnlySet<SyncDataType> Held)> CopyInsulinsAsync(
        HashSet<SyncDataType> activeTypes, ReadAccess access, NocturneRemoteConnectorConfiguration config,
        SyncResult result, CancellationToken ct)
    {
        var none = new HashSet<SyncDataType>();
        if (!activeTypes.Contains(SyncDataType.PatientInsulins) && !activeTypes.Overlaps(ReferToInsulins))
            return (MirroredRows.None, none);

        var (insulins, unknown) = await CopyRowsAsync<PatientInsulin>(
            SyncDataType.PatientInsulins, NocturneRemoteConstants.PatientInsulins, CopiedInsulinsKey, row => row.Id,
            (publisher, sent, before, _) => publisher.Treatments.MirrorPatientInsulinsAsync(sent, before, ConnectorSource, ct),
            access, config, result, ct);
        if (unknown is not CopiesUnknown.Lost
            && (unknown is not CopiesUnknown.NotRead || Publisher is not { IsAvailable: true } publisher
                || await publisher.Treatments.HasPatientInsulinsAsync(ct)))
            return (insulins, none);

        foreach (var type in AddInsulins)
            RecordFetchFailure(result, type, activeTypes, $"{type} wait until the insulins of the remote are known");
        return (insulins, AddInsulins);
    }

    /// <summary>
    ///     Copies the remote's patient devices, where a type of the run asks for them or refers to them, and answers
    ///     what the records refer to.
    /// </summary>
    private async Task<MirroredRows> CopyDevicesAsync(
        HashSet<SyncDataType> activeTypes, ReadAccess access, NocturneRemoteConnectorConfiguration config,
        SyncResult result, CancellationToken ct) =>
        activeTypes.Contains(SyncDataType.PatientDevices) || activeTypes.Overlaps(ReferToDevices)
            ? (await CopyRowsAsync<PatientDevice>(
                SyncDataType.PatientDevices, NocturneRemoteConstants.PatientDevices, CopiedDevicesKey, row => row.Id,
                (publisher, sent, before, redo) => publisher.Device.MirrorPatientDevicesAsync(sent, before, redo, ConnectorSource, ct),
                access, config, result, ct, unfinishedKey: UnfinishedDevicesKey)).Rows
            : MirroredRows.None;

    private enum CopiesUnknown
    {
        /// <summary>The copies are known. A token without the right to read the remote's rows changes nothing about them.</summary>
        No,

        /// <summary>The remote or the store failed, and no earlier sync copied a row.</summary>
        NotRead,

        /// <summary>There can be copies, and this run cannot tell which rows they are.</summary>
        Lost,
    }

    /// <param name="unfinishedKey">
    ///     Where the rows of a publish that failed are kept, for a type whose publish can have stored the rows and left
    ///     out work that depends on their change. The next publish does that work for each as for a new one.
    /// </param>
    /// <returns>
    ///     What the tenant holds, which is what earlier syncs copied when this one could read or store nothing.
    /// </returns>
    private async Task<(MirroredRows Rows, CopiesUnknown Unknown)> CopyRowsAsync<T>(
        SyncDataType type, string endpoint, string copiedKey, Func<T, Guid> idOf,
        Func<IConnectorPublisher, IReadOnlyList<T>, IReadOnlyCollection<Guid>, IReadOnlyCollection<Guid>, Task<MirroredRows?>> mirror,
        ReadAccess access, NocturneRemoteConnectorConfiguration config, SyncResult result, CancellationToken ct,
        string? unfinishedKey = null)
        where T : class
    {
        var publisher = Publisher is { IsAvailable: true } available ? available : null;
        List<Guid>? before = null;
        T[] unfinished = [];
        var failed = false;
        try
        {
            var stored = await VendorStateAsync<List<Guid>>(copiedKey, ct);
            before = stored ?? [];
            List<Guid> redo = unfinishedKey is null ? [] : await VendorStateAsync<List<Guid>>(unfinishedKey, ct) ?? [];
            // A copy of a row with no id cannot be recognized, so every sync would add another.
            T[] sent =
            [
                .. (await FetchOrFailAsync<T[]>(endpoint, endpoint, config, ct, whenNotFound: []))
                    .Where(row => idOf(row) != Guid.Empty),
            ];
            access.Read.Add(type);
            unfinished = sent;

            // As for every other type, an empty answer publishes nothing and so cannot fail to.
            var rows = publisher is not null ? await mirror(publisher, sent, before, redo)
                : sent.Length == 0 ? MirroredRows.None
                : null;
            if (rows is not null)
                unfinished = [];
            if (rows is { Follows: false } && stored is null && sent.Length > 0)
                await WriteStateBestEffortAsync(
                    $"record that no {type} are copied",
                    () => SetVendorStateAsync<List<Guid>>(copiedKey, [], ct), ct);
            if (rows is { Follows: true })
            {
                RecordPublishOutcome(result, type, sent.Length, success: true);
                var added = sent.Select(idOf).Except(before).ToList();
                if (added.Count > 0)
                    await WriteStateBestEffortAsync(
                        $"record which {type} were copied",
                        () => SetVendorStateAsync<List<Guid>>(copiedKey, [.. before, .. added], ct), ct);
            }

            if (rows is not null && redo.Count > 0 && sent.Length > 0)
                await WriteStateBestEffortAsync(
                    $"record that the {type} are complete",
                    () => SetVendorStateAsync<List<Guid>>(unfinishedKey!, null, ct), ct);

            if (rows is not null)
                return (rows, CopiesUnknown.No);

            RecordPublishOutcome(result, type, 0, success: false);
            failed = true;
        }
        catch (TokenLacksRightException ex)
        {
            access.Refuse(type, ex, _logger);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            RecordTypeSyncError(result, type.ToString(), ex);
            failed = true;
        }
        finally
        {
            // Also when the run is cancelled, which ends the publish between the rows and the work.
            if (unfinishedKey is not null && unfinished.Length > 0)
                await WriteStateBestEffortAsync(
                    $"record which {type} are not complete",
                    () => SetVendorStateAsync<List<Guid>>(
                        unfinishedKey, [.. unfinished.Select(idOf)], CancellationToken.None),
                    CancellationToken.None);
        }

        if (before is null)
            return (MirroredRows.None, CopiesUnknown.Lost);

        var held = publisher is not null && before.Count > 0 ? await mirror(publisher, [], before, []) : null;
        return held is not null ? (held, CopiesUnknown.No)
            : before.Count > 0 ? (MirroredRows.None, CopiesUnknown.Lost)
            : (MirroredRows.None, failed ? CopiesUnknown.NotRead : CopiesUnknown.No);
    }

    /// <summary>Which types a run read, and which its token has no right to read.</summary>
    private sealed class ReadAccess
    {
        public HashSet<SyncDataType> Read { get; } = [];

        public HashSet<SyncDataType> Refused { get; } = [];

        public void Refuse(SyncDataType type, TokenLacksRightException refusal, ILogger logger)
        {
            Refused.Add(type);
            logger.LogInformation("{Type} are not copied: {Reason}", type, refusal.Message);
        }
    }

    /// <summary>
    ///     The remote refused a read because the token lacks <paramref name="scope"/>, which the person chose when they
    ///     made it. The type is left out and named to them, and the sync is good without it.
    /// </summary>
    private sealed class TokenLacksRightException(string scope) : Exception($"the token does not have the '{scope}' scope");

    /// <summary>
    ///     Keeps the types the token has no right to read where the connection list finds them. A type this run did not
    ///     get an answer about keeps what the last answer said.
    /// </summary>
    private Task RememberTypesNotPermittedAsync(
        ReadAccess access, NocturneRemoteConnectorConfiguration config, CancellationToken ct) =>
        WriteStateBestEffortAsync(
            "record which types the token may not read",
            async () =>
            {
                var stored = await VendorStateAsync<List<string>>(ConnectorTypesNotPermitted.VendorStateKey, ct) ?? [];
                var enabled = config.GetEnabledDataTypes(SupportedDataTypes).Select(type => type.ToString()).ToHashSet();
                var read = access.Read.Select(type => type.ToString()).ToHashSet();
                var now = stored.Where(type => enabled.Contains(type) && !read.Contains(type))
                    .Union(access.Refused.Select(type => type.ToString()))
                    .Order(StringComparer.Ordinal).ToList();
                if (!now.SequenceEqual(stored))
                    await SetVendorStateAsync(
                        ConnectorTypesNotPermitted.VendorStateKey, now.Count == 0 ? null : now, ct);
            },
            ct);
}
