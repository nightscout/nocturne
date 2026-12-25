using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// Service interface for AR2 forecasting with 1:1 legacy JavaScript compatibility.
/// </summary>
/// <seealso cref="DData"/>
/// <seealso cref="Ar2Properties"/>
/// <seealso cref="ForecastPoint"/>
public interface IAr2Service
{
    /// <summary>
    /// Calculate AR2 forecast for glucose predictions. The forecast starts from the <c>mean</c> and
    /// <c>mills</c> of <paramref name="bgNowProperties"/> and the <c>mean5MinsAgo</c> of
    /// <paramref name="deltaProperties"/>; its alarm level comes from the thresholds in
    /// <paramref name="settings"/>.
    /// </summary>
    Task<Ar2Properties> CalculateForecastAsync(
        DData ddata,
        Dictionary<string, object> bgNowProperties,
        Dictionary<string, object> deltaProperties,
        Dictionary<string, object> settings,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Check if conditions are suitable for forecasting
    /// </summary>
    /// <returns>True if forecasting is possible</returns>
    bool CanForecast(
        Dictionary<string, object> bgNowProperties,
        Dictionary<string, object> deltaProperties
    );
}
