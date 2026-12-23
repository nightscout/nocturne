using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     The document id of a pump's settings snapshot, shared by the v3 and SSV2 profile mappers so one
///     snapshot has one id on either path. The pump that owns the bare keys
///     (<see cref="BareKeyOwner"/>) keeps <c>glooko_{mills}</c>; another pump's snapshot is keyed by
///     its guid as well, so two pumps with a snapshot at one instant never share a document.
/// </summary>
internal static class GlookoProfileIds
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    /// <param name="mills">The snapshot's time as Unix milliseconds.</param>
    /// <param name="pumpGuid">The pump the snapshot belongs to, or null when the feed names none.</param>
    /// <param name="bareKeyOwner">The guid of the pump that owns the bare keys, or null when none is recorded.</param>
    internal static string Of(long mills, string? pumpGuid, string? bareKeyOwner) =>
        string.IsNullOrWhiteSpace(pumpGuid) || string.IsNullOrWhiteSpace(bareKeyOwner) || pumpGuid == bareKeyOwner
            ? LegacyIds.Of(mills)
            : LegacyIds.Of(pumpGuid, mills);
}
