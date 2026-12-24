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

    /// <summary>The types <see cref="CopyPatientRecordAsync"/> copies, before every other.</summary>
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
    ///     Copies the remote's patient insulins and devices, where a type of the run asks for them or refers to them,
    ///     and answers what the records refer to with the types this run has to leave alone.
    /// </summary>
    /// <remarks>
    ///     A tenant copies the insulins only while it has none, and the first dose stored adds one. So when the remote
    ///     does not say which insulins it has to a tenant with none, the doses wait for the sync in which it does.
    /// </remarks>
    private async Task<(PatientLinks Links, IReadOnlySet<SyncDataType> Held)> CopyPatientRecordAsync(
        HashSet<SyncDataType> activeTypes, ReadAccess access, NocturneRemoteConnectorConfiguration config,
        SyncResult result, CancellationToken ct)
    {
        IReadOnlySet<SyncDataType> held = new HashSet<SyncDataType>();
        var insulins = MirroredRows.None;
        if (activeTypes.Contains(SyncDataType.PatientInsulins) || activeTypes.Overlaps(ReferToInsulins))
        {
            var (rows, failed) = await CopyRowsAsync<PatientInsulin>(
                SyncDataType.PatientInsulins, NocturneRemoteConstants.PatientInsulins, CopiedInsulinsKey, row => row.Id,
                (publisher, sent, before) => publisher.Treatments.MirrorPatientInsulinsAsync(sent, before, ConnectorSource, ct),
                access, config, result, ct);
            insulins = rows;
            if (failed && !rows.Follows && Publisher is { IsAvailable: true } publisher
                && !await publisher.Treatments.HasPatientInsulinsAsync(ct))
                held = AddInsulins;
        }

        var devices = MirroredRows.None;
        if (activeTypes.Contains(SyncDataType.PatientDevices) || activeTypes.Overlaps(ReferToDevices))
            (devices, _) = await CopyRowsAsync<PatientDevice>(
                SyncDataType.PatientDevices, NocturneRemoteConstants.PatientDevices, CopiedDevicesKey, row => row.Id,
                (publisher, sent, before) => publisher.Device.MirrorPatientDevicesAsync(sent, before, ConnectorSource, ct),
                access, config, result, ct);

        return (new PatientLinks(devices, insulins), held);
    }

    /// <returns>
    ///     What the tenant holds, which is what earlier syncs copied when this one could read or store nothing, and
    ///     whether it failed. A token without the right to read is no failure.
    /// </returns>
    private async Task<(MirroredRows Rows, bool Failed)> CopyRowsAsync<T>(
        SyncDataType type, string endpoint, string copiedKey, Func<T, Guid> idOf,
        Func<IConnectorPublisher, IReadOnlyList<T>, IReadOnlyCollection<Guid>, Task<MirroredRows?>> mirror,
        ReadAccess access, NocturneRemoteConnectorConfiguration config, SyncResult result, CancellationToken ct)
        where T : class
    {
        if (Publisher is not { IsAvailable: true } publisher)
        {
            RecordPublishOutcome(result, type, 0, success: false);
            return (MirroredRows.None, true);
        }

        List<Guid> before = [];
        var failed = false;
        try
        {
            before = await VendorStateAsync<List<Guid>>(copiedKey, ct) ?? [];
            var sent = await FetchOrFailAsync<T[]>(endpoint, endpoint, config, ct, whenNotFound: []);
            access.Read.Add(type);

            var rows = await mirror(publisher, sent, before);
            if (rows is { Follows: true })
            {
                RecordPublishOutcome(result, type, sent.Length, success: true);
                var added = sent.Select(idOf).Except(before).ToList();
                if (added.Count > 0)
                    await WriteStateBestEffortAsync(
                        $"record which {type} were copied",
                        () => SetVendorStateAsync<List<Guid>>(copiedKey, [.. before, .. added], ct), ct);
            }

            if (rows is not null)
                return (rows, false);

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

        return (before.Count == 0 ? MirroredRows.None : await mirror(publisher, [], before) ?? MirroredRows.None, failed);
    }

    /// <summary>Which types a run read, and which its token has no right to read.</summary>
    private sealed class ReadAccess
    {
        public HashSet<SyncDataType> Read { get; } = [];

        public List<SyncDataType> Refused { get; } = [];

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
