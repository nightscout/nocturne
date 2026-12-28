using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyFitnessPal.Mappers;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.MyFitnessPal.Configurations;

[ConnectorRegistration(
    "MyFitnessPal",
    ServiceNames.MyFitnessPalConnector,
    "MYFITNESSPAL",
    "ConnectSource.MyFitnessPal",
    DataSources.MyFitnessPalConnector,
    "myfitnesspal",
    ConnectorCategory.Nutrition,
    "Sync food diary entries from MyFitnessPal for meal matching",
    "MyFitnessPal",
    Manufacturer = null, Relay = false,
    SupportsHistoricalSync = true,
    SupportsManualSync = true,
    DefaultActiveThresholdMinutes = 180,
    DefaultStaleThresholdMinutes = 360,
    SupportedDataTypes = [SyncDataType.Food]
)]
public class MyFitnessPalConnectorConfiguration : BaseConnectorConfiguration
{
    public MyFitnessPalConnectorConfiguration()
    {
        ConnectSource = ConnectSource.MyFitnessPal;
        SyncIntervalMinutes = 15;
    }

    [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
    public string Username { get; set; } = string.Empty;

    [ConnectorProperty(ConnectorPropertyKey.Password, Secret = true)]
    public string? Password { get; set; }

    /// <summary>
    ///     Long-lived refresh token minted from the password grant. Once present it is used in
    ///     preference to the password, and is rewritten after each rotation.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.RefreshToken, Secret = true)]
    public string? RefreshToken { get; set; }

    /// <summary>
    ///     The username <see cref="RefreshToken"/> belongs to, stored with it. A token a person entered has none.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.RefreshTokenUsername, Hidden = true, Secret = true)]
    public string? RefreshTokenUsername { get; init; }

    /// <summary>
    ///     MyFitnessPal numeric user id returned by the token endpoint, sent as the
    ///     <c>mfp-user-id</c> header. Derived automatically, so it is not a form field.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.UserId, Hidden = true, TrimmedWhenBound = true)]
    public string? UserId { get; set; }

    [ConnectorProperty(ConnectorPropertyKey.LookbackDays, DefaultValue = "7", MinValue = 1, MaxValue = 365)]
    public int LookbackDays { get; set; } = 7;

    /// <inheritdoc />
    /// <remarks>
    /// Only with no offset of its own (<see cref="MyFitnessPalClock.NeedsTenantZone"/>). Over the whole diary, so it
    /// reaches every stored entry.
    /// </remarks>
    public override DateTime? TimelineReadFrom(DateTime now) =>
        MyFitnessPalClock.NeedsTenantZone(TimezoneOffset) ? MyFitnessPalConstants.DiaryStart : null;
}
