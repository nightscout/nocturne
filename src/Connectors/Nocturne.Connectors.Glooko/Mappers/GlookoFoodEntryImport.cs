using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <param name="Entry">The food entry to import.</param>
/// <param name="CarbIntakeLegacyId">
///     The legacy id the carb intake of <paramref name="Entry"/> is stored under.
/// </param>
/// <param name="GraphCarbIntakeLegacyId">
///     The legacy id the same carbs are stored under when they came from the graph
///     (<see cref="GlookoV4TreatmentMapper.GraphCarbIntakeLegacyId"/>), or null where there is none.
/// </param>
public sealed record GlookoFoodEntryImport(
    ConnectorFoodEntryImport Entry, string CarbIntakeLegacyId, string? GraphCarbIntakeLegacyId = null);
