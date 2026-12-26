using Nocturne.Core.Models;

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
    /// <returns>The suggestions created, and why the night was not judged when it was not</returns>
    Task<NightDetectionResult> DetectForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default);
}
