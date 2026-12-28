using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>Stores that answer a ranged read with the records of the range, as the repositories do.</summary>
internal static class PumpDeliveryStores
{
    /// <summary>
    /// Holds <paramref name="spans"/> as <see cref="IStateSpanRepository.GetByCategories"/> reads them: those
    /// starting within the window or closing in it, and from before it only the newest span of the suspension
    /// line, and that only if it is open. The newest suspension is held as
    /// <see cref="IStateSpanRepository.GetNewestPumpSuspensionAsync"/> reads it.
    /// </summary>
    public static void HoldPumpModeLikeTheRepository(Mock<IStateSpanRepository> store, params StateSpan[] spans)
    {
        store
            .Setup(s => s.GetNewestPumpSuspensionAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime to, CancellationToken _) => spans
                .Where(s => s.Category == StateSpanCategory.PumpMode && PumpModeLines.IsSuspension(s.State)
                    && s.StartTimestamp <= to && s.EndTimestamp != s.StartTimestamp)
                .MaxBy(s => s.StartTimestamp));
        store
            .Setup(s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<StateSpanCategory> categories, DateTime? from, DateTime? to, CancellationToken _) =>
                categories.ToDictionary(c => c, c =>
                {
                    var started = spans.Where(s => s.Category == c && (to is null || s.StartTimestamp <= to)).ToList();
                    if (from is null)
                        return started;
                    var inWindow = started.Where(s => s.StartTimestamp >= from || s.EndTimestamp >= from);
                    var carried = started
                        .Where(s => s.StartTimestamp < from && s.EndTimestamp != s.StartTimestamp)
                        .GroupBy(s => PumpModeLines.Of(s.State))
                        .Select(g => g.MaxBy(s => s.StartTimestamp)!)
                        .Where(s => s.EndTimestamp is null);
                    return started.Where(s => inWindow.Contains(s) || carried.Contains(s)).ToList();
                }));
    }

    public static void HoldTempBasals(Mock<ITempBasalRepository> store, params TempBasal[] tempBasals)
    {
        store
            .Setup(r => r.GetDeliveriesAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, IReadOnlyCollection<string>? sources, CancellationToken _) =>
                (IEnumerable<TempBasal>)
                [
                    .. tempBasals
                        .Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to && OfSources(t.DataSource, sources))
                        .OrderBy(t => t.StartTimestamp),
                ]);
        store
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int offset, bool descending, CancellationToken _) =>
                (IEnumerable<TempBasal>)
                [
                    .. tempBasals
                        .Where(t => (from is null || t.StartTimestamp >= from) && (to is null || t.StartTimestamp <= to))
                        .OrderBy(t => t.StartTimestamp.Ticks * (descending ? -1 : 1))
                        .Skip(offset).Take(limit),
                ]);
    }

    public static void HoldBoluses(Mock<IBolusRepository> store, params Bolus[] boluses)
    {
        store
            .Setup(r => r.GetAlgorithmTimesAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, IReadOnlyCollection<string>? sources, CancellationToken _) =>
                (IEnumerable<DateTime>)
                [
                    .. boluses
                        .Where(b => b.Kind == BolusKind.Algorithm && b.Timestamp >= from && b.Timestamp <= to && OfSources(b.DataSource, sources))
                        .Select(b => b.Timestamp)
                        .Order(),
                ]);
        store
            .Setup(r => r.GetExtendedRunningAtAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime at, CancellationToken _) =>
                (IEnumerable<Bolus>)
                [
                    .. boluses
                        .Where(b => b.BolusType is Core.Models.V4.BolusType.Square or Core.Models.V4.BolusType.Dual
                            && b.Timestamp < at && (at - b.Timestamp).TotalMinutes < b.Duration)
                        .OrderBy(b => b.Timestamp),
                ]);
        store
            .Setup(r => r.GetExtendedStartedWithinAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) =>
                (IEnumerable<Bolus>)
                [
                    .. boluses
                        .Where(b => b.BolusType is Core.Models.V4.BolusType.Square or Core.Models.V4.BolusType.Dual && b.Timestamp >= from && b.Timestamp <= to)
                        .OrderBy(b => b.Timestamp),
                ]);
        store
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, BolusKind? kind,
                    DateTime? _, Guid? _, CancellationToken _) =>
                (IEnumerable<Bolus>)
                [
                    .. boluses
                        .Where(b => (from is null || b.Timestamp >= from) && (to is null || b.Timestamp <= to))
                        .Where(b => kind is null || b.Kind == kind)
                        .OrderBy(b => b.Timestamp)
                        .Take(limit),
                ]);
    }

    public static void HoldBasalInjections(Mock<IBasalInjectionRepository> store, params BasalInjection[] injections) =>
        store
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                (IEnumerable<BasalInjection>)
                [
                    .. injections
                        .Where(i => (from is null || i.Timestamp >= from) && (to is null || i.Timestamp <= to))
                        .OrderBy(i => i.Timestamp)
                        .Take(limit),
                ]);

    private static bool OfSources(string? dataSource, IReadOnlyCollection<string>? sources) =>
        sources is null || (dataSource is not null && sources.Contains(dataSource));
}
