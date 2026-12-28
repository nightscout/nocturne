using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>
/// Service interface for properties operations with 1:1 legacy JavaScript compatibility
/// Handles sandbox properties and client settings
/// </summary>
public interface IPropertiesService
{
    /// <returns>All available properties</returns>
    Task<Dictionary<string, object>> GetAllPropertiesAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// All properties, built from the loaded collections and the IOB/COB reading the caller already holds, null when it could
    /// not be read. A property that reads a collection left out is missing, empty or zero.
    /// </summary>
    Task<Dictionary<string, object>> GetAllPropertiesAsync(
        DData ddata,
        IobCobReading? iobCob,
        CancellationToken cancellationToken = default
    );

    /// <returns>Selected properties</returns>
    Task<Dictionary<string, object>> GetPropertiesAsync(
        IEnumerable<string> propertyNames,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Apply security filtering to remove sensitive properties
    /// </summary>
    /// <param name="properties">Properties to filter</param>
    /// <returns>Filtered properties with sensitive data removed</returns>
    Dictionary<string, object> ApplySecurityFiltering(Dictionary<string, object> properties);
}
