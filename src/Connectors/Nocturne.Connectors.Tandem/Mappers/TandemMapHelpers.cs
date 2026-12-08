using System.Globalization;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>Shared helpers and constants for the Tandem event-to-model mappers.</summary>
public static class TandemMapHelpers
{
    /// <summary>Data source / device id stamped on every record this connector publishes.</summary>
    public const string Source = DataSources.TConnectSyncConnector;

    /// <summary>Rounds an insulin amount to two decimals, mirroring tconnectsync's insulin_float_round.</summary>
    public static double Round2(double amount) => ScaledRounding.Round(amount, 2);

    /// <summary>Converts a milliunit amount to whole units (rounded to two decimals).</summary>
    public static double MilliunitsToUnits(double milliunits) => Round2(milliunits / 1000.0);

    /// <summary>The key part that names <paramref name="ev"/> in a record id of <paramref name="pump"/>.</summary>
    public static string EventKey(TandemPumpKey pump, TandemPumpEvent ev) => pump.KeyOf(ev.SequenceGroup, ev.SeqNum);

    /// <summary>The key part that names <paramref name="number"/> (a sequence number, or a bolus id) within <paramref name="sequenceGroup"/> in a record id of <paramref name="pump"/>.</summary>
    public static string EventKey(TandemPumpKey pump, long sequenceGroup, long number) => pump.KeyOf(sequenceGroup, number);

    /// <summary>
    /// The key part that names <paramref name="number"/> (a sequence number, or a bolus id) within
    /// <paramref name="sequenceGroup"/>: the number alone in group 0, else the group, a dash and the number.
    /// </summary>
    /// <remarks>
    /// Sequence numbers start again in a new group, so a key without the group would name an old
    /// record. Group 0 keeps the bare number because every record stored before the group was read
    /// came from group 0, and its key must not change. The dash keeps a grouped key apart from a key
    /// of two bare numbers.
    /// </remarks>
    public static string EventKey(long sequenceGroup, long number) =>
        sequenceGroup == 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{sequenceGroup}-{number}");
}
