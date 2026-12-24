using Nocturne.Core.Models;

namespace Nocturne.Widget.Contracts.Helpers;

/// <summary>The words of the glucose statistics cards.</summary>
public static class StatisticsCardText
{
    /// <summary>What a card with no figures for <paramref name="period"/> says.</summary>
    public static string Empty(PeriodStatistics? period) =>
        period?.WithheldParts.Contains(StatisticsPart.Glucose) == true
            ? AccessRefusal.Text
            : "Not enough recent data.";
}
