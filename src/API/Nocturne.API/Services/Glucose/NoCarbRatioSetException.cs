namespace Nocturne.API.Services.Glucose;

/// <summary>
/// No carb ratio is set at the forecast's anchor, so oref has nothing to weigh carbs with and there is
/// no forecast.
/// </summary>
public sealed class NoCarbRatioSetException()
    : InvalidOperationException("No carb ratio is set, so there is no forecast.");
