namespace Nocturne.API.Services.Glucose;

/// <summary>
/// The forecast source has no forecast to give, as for a tenant with no readings or no loop upload.
/// <see cref="NoForecastException"/> is the case where a profile setting is missing.
/// </summary>
public sealed class NoForecastToGiveException(string message) : InvalidOperationException(message);
