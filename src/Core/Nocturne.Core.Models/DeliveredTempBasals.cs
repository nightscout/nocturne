using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Temp basal pieces as delivered inside a window (<c>StatisticsService.DeliveredWithin</c>), with where
/// the window starts: an extended bolus whose record began before it belongs to a meal the window does not hold.
/// </summary>
public sealed record DeliveredTempBasals(IReadOnlyList<TempBasal> Pieces, long WindowStartMills);
