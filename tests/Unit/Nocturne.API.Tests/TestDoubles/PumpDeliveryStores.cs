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
    /// line, and that only if it is open.
    /// </summary>
    public static void HoldPumpModeLikeTheRepository(Mock<IStateSpanRepository> store, params StateSpan[] spans) =>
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

    public static void HoldTempBasals(Mock<ITempBasalRepository> store, params TempBasal[] tempBasals) =>
        store
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                (IEnumerable<TempBasal>)
                [
                    .. tempBasals
                        .Where(t => (from is null || t.StartTimestamp >= from) && (to is null || t.StartTimestamp <= to))
                        .OrderBy(t => t.StartTimestamp)
                        .Take(limit),
                ]);

    public static void HoldBoluses(Mock<IBolusRepository> store, params Bolus[] boluses) =>
        store
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, BolusKind? _,
                    DateTime? _, Guid? _, CancellationToken _) =>
                (IEnumerable<Bolus>)
                [
                    .. boluses
                        .Where(b => (from is null || b.Timestamp >= from) && (to is null || b.Timestamp <= to))
                        .OrderBy(b => b.Timestamp)
                        .Take(limit),
                ]);
}
