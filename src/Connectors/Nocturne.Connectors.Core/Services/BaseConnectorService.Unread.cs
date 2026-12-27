using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

public abstract partial class BaseConnectorService<TConfig>
{
    /// <summary>
    ///     What this run could not read. A connector reports here each record it leaves out for a value it cannot read,
    ///     and each record of the same feed that it did read, which ends the note an earlier run left. The run's
    ///     <see cref="SyncResult"/> takes its counts from here.
    /// </summary>
    protected UnreadRecordLog Unread { get; private set; } = new();

    private IUnreadRecordKeeper? UnreadKeeper => _publisher is { IsAvailable: true } p ? p.Unread : null;

    private async Task<IReadOnlyDictionary<string, UnreadRecordKind>?> StandingUnreadAsync(
        IUnreadRecordKeeper? keeper, CancellationToken cancellationToken)
    {
        if (keeper is null)
            return null;

        try
        {
            return await keeper.StandingAsync(ConnectorSource, cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Could not load what earlier runs could not read", ConnectorSource);
            return null;
        }
    }

    /// <remarks>
    ///     Also after a run that failed or was cancelled, and with no cancellation: the run may have moved its resume
    ///     point past a record it left out, so no later run would report that record. And also when there is nothing to
    ///     keep: the store then repairs a notification that an earlier run or a dismissal could not bring in line.
    /// </remarks>
    private async Task KeepUnreadAsync(IUnreadRecordKeeper? keeper)
    {
        if (keeper is null)
            return;

        try
        {
            await keeper.KeepAsync(ConnectorSource, Unread.LeftOut, Unread.Read, CancellationToken.None);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, CancellationToken.None))
        {
            _logger.LogError(
                ex, "[{ConnectorSource}] Could not keep the {Count} records that could not be read", ConnectorSource, Unread.LeftOut.Count);
        }
    }

    private static bool IsDose(UnreadRecord record) => record.Kind is UnreadRecordKind.Carbs or UnreadRecordKind.Insulin;

    private void CountUnread(SyncResult result)
    {
        result.ItemsUnreadable = Unread.LeftOut.Count(record => record.Kind is UnreadRecordKind.Record) + Unread.CountedOnly;
        result.DosesUnreadable = Unread.LeftOut.Count(IsDose);
        result.DosesRedated = Unread.Redated.Count(IsDose);
        result.UnreadableBasalPrograms.Clear();
        result.UnreadableBasalPrograms.AddRange(Unread.LeftOut
            .Where(record => record.Kind is UnreadRecordKind.BasalProgram)
            .Select(record => new UnreadableBasalProgram(record.Name ?? "", record.KeepsEarlierVersion, record.IsActive)));
    }
}
