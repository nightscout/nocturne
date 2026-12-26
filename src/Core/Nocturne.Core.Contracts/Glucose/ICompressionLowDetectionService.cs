namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// Service for detecting compression lows in overnight glucose data.
/// </summary>
/// <seealso cref="ICompressionLowService"/>
public interface ICompressionLowDetectionService
{
    /// <summary>
    /// Run detection for a specific night (the date sleep started; for manual triggering/testing)
    /// </summary>
    /// <returns>Number of suggestions created</returns>
    Task<int> DetectForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default);
}
