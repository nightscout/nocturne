using System.Globalization;

namespace Nocturne.Tv.Core.Alerts;

/// <summary>What the TV says of an alert, the same when it draws it and when it reads it aloud.</summary>
public static class AlertWords
{
    public const string NoContact = "No contact with Nocturne. This can be out of date.";

    public const string OpenToReconnect = "Open the Nocturne app to reconnect";

    public static string Heading(string? person, TvAlert alert) => person is null ? alert.RuleName : $"{person}: {alert.RuleName}";

    /// <param name="card">The card.</param>
    /// <param name="clock">The time of the site, so not the clock the screen runs on.</param>
    public static string Detail(AlertCard card, DateTimeOffset clock)
    {
        if (card.AcknowledgeFailed)
            return "Could not acknowledge. The alert is still active.";
        return card.Stale ? NoContact : Started(card.Alert, clock);
    }

    public static string Started(TvAlert alert, DateTimeOffset clock)
    {
        var minutes = (int)(clock - alert.StartedAt).TotalMinutes;
        return minutes switch
        {
            < 1 => "Started just now",
            < 60 => $"Started {minutes.ToString(CultureInfo.InvariantCulture)} min ago",
            _ => $"Started {(minutes / 60).ToString(CultureInfo.InvariantCulture)} h ago",
        };
    }

    public static string Ended(string person) => $"No more alerts for {person}";
}
