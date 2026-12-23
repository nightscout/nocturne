using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The CGM readings of one V3 graph answer.</summary>
/// <param name="Readings">The readings to store.</param>
/// <param name="WithoutUnit">How many readings were left out because nothing names their glucose unit.</param>
public sealed record GlookoV3Cgm(List<SensorGlucose> Readings, int WithoutUnit);
