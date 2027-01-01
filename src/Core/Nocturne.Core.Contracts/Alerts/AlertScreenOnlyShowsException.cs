namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// An alert screen, such as a TV, that was connected without <c>alerts.readwrite</c> tried to answer an alert.
/// The API's refusal filter answers it as a 403.
/// </summary>
public sealed class AlertScreenOnlyShowsException()
    : Exception("This device was connected to show alerts only, so it cannot acknowledge them.");
