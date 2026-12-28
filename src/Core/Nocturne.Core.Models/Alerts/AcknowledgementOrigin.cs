namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// What a client says about where an acknowledgement came from. It stands beside who acknowledged and when
/// the server received it, and replaces neither.
/// </summary>
/// <param name="App">The name of the app that sent it.</param>
/// <param name="GivenAt">When the person gave it, which is earlier than its arrival when it was given offline.</param>
public sealed record AcknowledgementOrigin(string? App, DateTime? GivenAt)
{
    /// <summary>The app's name as it is stored: trimmed, and null when the app gave none.</summary>
    public string? AppName => string.IsNullOrWhiteSpace(App) ? null : App.Trim();

    /// <summary>Whether the person gave it before an alert that opened at <paramref name="openedAt"/> was there to answer.</summary>
    public bool GivenBefore(DateTime openedAt) => GivenAt < openedAt;

    /// <summary>
    /// <see cref="GivenAt"/> for an alert that opened at <paramref name="openedAt"/>, or null when it cannot be
    /// true: it is before the alert opened, or later than <paramref name="arrivedAt"/> by more than a device's
    /// clock may run ahead (<see cref="DeviceClockSkew"/>). A time ahead by less is the time of arrival.
    /// </summary>
    public DateTime? CredibleGivenAt(DateTime openedAt, DateTime arrivedAt) => GivenAt switch
    {
        { } at when GivenBefore(openedAt) || at > DeviceClockSkew.LatestCredible(arrivedAt) => null,
        { } at when at > arrivedAt => arrivedAt,
        var at => at,
    };
}
