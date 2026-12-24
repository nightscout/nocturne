using Nocturne.Core.Models;

namespace Nocturne.Widget.Contracts.Helpers;

/// <summary>The words of the glucose statistics cards.</summary>
public static class StatisticsCardText
{
    /// <summary>What a card with no figures for <paramref name="period"/> says: the web app's words when the glucose is not shared.</summary>
    public static string Empty(PeriodStatistics? period) =>
        period?.WithheldParts.Contains(StatisticsPart.Glucose) == true
            ? "Not available with your access"
            : "Not enough recent data.";
}
