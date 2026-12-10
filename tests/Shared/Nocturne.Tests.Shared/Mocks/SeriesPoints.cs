using Nocturne.Core.Models.V4;

namespace Nocturne.Tests.Shared.Mocks;

/// <summary>Series points with no IOB time, IOB parts, device or correlation id, for tests that read none of them.</summary>
public static class SeriesPoints
{
    public static ApsIobCobPoint Aps(
        DateTime timestamp, double? iob, double? cob = null, bool? closedLoop = null, ApsCobFacts cobFacts = default) =>
        new(timestamp, iob, cob, closedLoop, cobFacts, null, null, null, null, null, null);

    public static PumpIobPoint Pump(DateTime timestamp, double? iob, double? bolusIob = null) =>
        new(timestamp, iob, bolusIob, null, null);
}
