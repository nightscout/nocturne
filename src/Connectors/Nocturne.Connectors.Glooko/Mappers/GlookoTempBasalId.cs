using System.Globalization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     The kinds of legacy id a Glooko temp basal is stored under. Each holds a time as Glooko sent it, before the
///     time zone history is applied, which in V2 can differ from the start (<see cref="GlookoTimeMapper.BasalTimes"/>):
///     in Unix seconds from the V3 graph, in ticks from the V2 feeds.
/// </summary>
public sealed class GlookoTempBasalId
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private static readonly List<GlookoTempBasalId> All = [];

    public static readonly GlookoTempBasalId V3Scheduled = Seconds("scheduledbasal");
    public static readonly GlookoTempBasalId V3Temporary = Seconds("tempbasal");
    public static readonly GlookoTempBasalId V3Suspend = Seconds("suspend_basal");
    public static readonly GlookoTempBasalId V3LgsPlgs = Seconds("lgsplgs_basal");
    public static readonly GlookoTempBasalId V2Scheduled = Ticks("v2_scheduledbasal");
    public static readonly GlookoTempBasalId V2Temporary = Ticks("v2_tempbasal");
    public static readonly GlookoTempBasalId V2Suspend = Ticks("v2_suspend_basal");

    /// <summary>Ends the id of a span whose raw start another span of its feed holds the id of (<see cref="GlookoRepeatedHour"/>).</summary>
    public const string Again = "_again";

    private readonly string _kind;
    private readonly Func<long, long> _toRawTicks;

    private GlookoTempBasalId(string kind, Func<long, long> toRawTicks)
    {
        _kind = kind;
        _toRawTicks = toRawTicks;
        All.Add(this);
    }

    /// <param name="start">The raw start, in the unit of the kind.</param>
    /// <param name="again">Whether the id ends in <see cref="Again"/>.</param>
    public string Of(long start, bool again = false) => LegacyIds.Of(_kind, start) + (again ? Again : "");

    /// <summary>The ids ending in <see cref="Again"/> that would belong to <paramref name="ids"/> and are not among them.</summary>
    public static IReadOnlySet<string> WithoutSecond(IEnumerable<string> ids)
    {
        var sent = ids.ToHashSet(StringComparer.Ordinal);
        return sent.Where(id => !id.EndsWith(Again, StringComparison.Ordinal)).Select(id => id + Again)
            .Where(id => !sent.Contains(id)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    ///     The raw start an id of any kind holds, in ticks, or null for any other id. All kinds are one sequence,
    ///     since the V2 and the V3 feeds give the same spans.
    /// </summary>
    public static SourcePosition? PositionOf(string legacyId)
    {
        foreach (var id in All)
            if (LegacyIds.KeyAfter(id._kind, legacyId) is { } key
                && long.TryParse(key.EndsWith(Again, StringComparison.Ordinal) ? key.AsSpan(..^Again.Length) : key, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
                return new SourcePosition(string.Empty, id._toRawTicks(start));

        return null;
    }

    private static GlookoTempBasalId Seconds(string kind) =>
        new(kind, seconds => DateTime.UnixEpoch.Ticks + seconds * TimeSpan.TicksPerSecond);

    private static GlookoTempBasalId Ticks(string kind) => new(kind, ticks => ticks);
}
