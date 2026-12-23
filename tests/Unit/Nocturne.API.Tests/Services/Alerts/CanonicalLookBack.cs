using Moq;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>The look-back reads of <see cref="ICanonicalGlucoseService"/> doubles, over a test's own readings.</summary>
internal static class CanonicalLookBack
{
    /// <summary>
    /// Answers <see cref="ICanonicalGlucoseService.GetLatestUsableAsync"/> and
    /// <see cref="ICanonicalGlucoseService.GetEarliestAsync"/> from <paramref name="stored"/>, read at each call.
    /// </summary>
    public static void LooksBackOver(
        this Mock<ICanonicalGlucoseService> canonical, Func<IEnumerable<SensorGlucose>> stored)
    {
        canonical
            .Setup(c => c.GetLatestUsableAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime since, DateTime notAfter, CancellationToken _) => stored()
                .Where(r => r.HasUsableValue() && r.Timestamp >= since && r.Timestamp <= notAfter)
                .MaxBy(r => r.Timestamp));
        canonical
            .Setup(c => c.GetEarliestAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime since, DateTime notAfter, SensorGlucose? after, CancellationToken _) => stored()
                .Where(r => r.Timestamp >= since && r.Timestamp <= notAfter && (after is null || r.Timestamp > after.Timestamp))
                .MinBy(r => r.Timestamp));
    }
}
