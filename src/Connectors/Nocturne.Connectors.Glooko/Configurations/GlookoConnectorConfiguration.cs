using System.Text.Json.Nodes;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Glooko.Configurations;

/// <summary>
///     Configuration specific to Glooko connector
/// </summary>
[ConnectorRegistration(
    "Glooko",
    ServiceNames.GlookoConnector,
    "GLOOKO",
    "ConnectSource.Glooko",
    DataSources.GlookoConnector,
    "glooko",
    ConnectorCategory.Sync,
    "Import data from Glooko platform",
    "Glooko",
    Manufacturer = null, Relay = true,
    SupportsHistoricalSync = true,
    HistoryReachUnit = HistoryReachUnit.Months,
    HistoryReachAmount = GlookoConstants.FullWalkMonths,
    SupportsManualSync = true,
    DefaultActiveThresholdMinutes = 180,
    DefaultStaleThresholdMinutes = 360,
    SupportedDataTypes = [
        SyncDataType.Glucose,
        SyncDataType.ManualBG,
        SyncDataType.Boluses,
        SyncDataType.BasalInjections,
        SyncDataType.CarbIntake,
        SyncDataType.Food,
        SyncDataType.TempBasals,
        SyncDataType.StateSpans,
        SyncDataType.DeviceEvents,
        SyncDataType.Profiles,
        SyncDataType.Notes,
        SyncDataType.Activity
    ],
    LegacyIdPrefix = "glooko"
)]
public class GlookoConnectorConfiguration : BaseConnectorConfiguration
{
    public GlookoConnectorConfiguration()
    {
        ConnectSource = ConnectSource.Glooko;
    }

    /// <summary>
    ///     Glooko account email
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Email, Required = true)]
    public string Email { get; init; } = string.Empty;

    /// <summary>
    ///     Glooko account password
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
    public string Password { get; init; } = string.Empty;

    /// <summary>
    ///     Glooko server region, or <see cref="GlookoConstants.RegionAuto"/> to ask Glooko which
    ///     server holds the account.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.Server,
        DefaultValue = GlookoConstants.RegionAuto,
        AllowedValues =
        [
            GlookoConstants.RegionAuto, GlookoConstants.RegionCA, GlookoConstants.RegionDEFR,
            GlookoConstants.RegionEU, GlookoConstants.RegionUS,
        ])]
    public string Server { get; init; } = GlookoConstants.RegionAuto;

    /// <summary>
    ///     Use v3 API for additional data types (alarms, automatic boluses, consumables).
    ///     This provides a single API call instead of multiple v2 calls.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.UseV3Api, DefaultValue = "true")]
    public bool UseV3Api { get; set; } = true;

    /// <summary>
    ///     Include CGM readings from v3 as backup to primary CGM source (e.g., xDrip).
    ///     Only use this if you want Glooko to fill gaps in your primary CGM data.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.V3IncludeCgmBackfill, DefaultValue = "false")]
    public bool V3IncludeCgmBackfill { get; set; } = false;

    /// <summary>
    ///     Let device-clock evidence from the Glooko account adjust time conversion automatically:
    ///     confirmed clock deviations correct imported timestamps, and a sustained change of the
    ///     account's declared timezone appends a timezone timeline entry. Evidence is recorded either
    ///     way; this only controls whether it moves data.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.AutoClockCorrection, DefaultValue = "false")]
    public bool AutoClockCorrection { get; set; } = false;

    /// <summary>
    ///     How many days back a background sync reaches once per <see cref="GlookoConstants.LookbackReadInterval"/>;
    ///     the runs between read <see cref="GlookoConstants.ShortWindow"/>. Glooko receives pump data in batches, days
    ///     after the fact, so the window is a fixed lookback rather than a resume point at the newest
    ///     stored record; anything that arrives later than this is picked up by the daily full walk
    ///     over <see cref="GlookoConstants.FullWalkMonths"/>. Ten days plus the one-day padding on
    ///     each side of the request fits one <see cref="GlookoConstants.SyncChunkSize"/> chunk (two
    ///     requests on the V3 path, seven on V2) with room for the clock and a timezone offset change inside the window. The
    ///     ceiling keeps a scheduled run to a handful of chunks — the full history is the walk's job.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.LookbackDays, DefaultValue = "10", MinValue = 1, MaxValue = 60)]
    public int LookbackDays { get; set; } = 10;

    /// <summary>
    ///     Sync via Glooko's granular SSV2 cursor protocol — the per-resource <c>/api/v2/{resource}</c>
    ///     endpoints the mobile app uses — instead of the date-windowed web graph/batch flow. When enabled
    ///     this path sources the data types incrementally by persisted per-resource cursor:
    ///     glucose from the raw per-reading <c>cgm/egvs</c> stream, plus boluses, basals, meter readings,
    ///     foods and device events (the latter from the net-new <c>pumps/events</c> feed). Pump modes have no
    ///     such feed and are read by window (<see cref="GlookoConstants.PumpModeFullWalkStamp"/>). The windowed
    ///     v2/v3 path is bypassed entirely, so <see cref="UseV3Api"/> has no effect while this is on.
    ///     Experimental; off by default.
    /// </summary>
    [ConnectorProperty(ConnectorPropertyKey.UseSsv2Sync, DefaultValue = "false")]
    public bool UseSsv2Sync { get; set; } = false;

    /// <summary>The mode the settings ask for.</summary>
    public GlookoReadMode ReadMode() =>
        UseSsv2Sync ? GlookoReadMode.Ssv2 : UseV3Api ? GlookoReadMode.V3 : GlookoReadMode.V2;

    /// <summary>What the stored records were read in, once <see cref="GoOnReading(GlookoReadState)"/> took it.</summary>
    /// <remarks>Not public: a save sets every public property that its document names.</remarks>
    internal GlookoReadState? ReadState { get; private set; }

    /// <inheritdoc />
    public override void GoOnReading(JsonNode? readMode)
    {
        if (GlookoReadState.Read(readMode) is { } state)
            GoOnReading(state);
    }

    /// <summary>Has the connector read in the mode of <paramref name="state"/>, whatever the settings ask for.</summary>
    public void GoOnReading(GlookoReadState state)
    {
        ReadState = state;
        UseSsv2Sync = state.Mode is GlookoReadMode.Ssv2;
        if (!UseSsv2Sync)
            UseV3Api = state.Mode is GlookoReadMode.V3;
    }

    /// <inheritdoc />
    public override JsonNode AskedReading() => new GlookoReadState(ReadMode()).ToJson();

    /// <summary>
    ///     The whole history on SSV2, whose cursors start at the account's first record. The
    ///     windowed V2/V3 path reads the registration's <see cref="GlookoConstants.FullWalkMonths"/>.
    /// </summary>
    public override ConnectorHistoryReach HistoryReach() =>
        UseSsv2Sync ? ConnectorHistoryReach.Whole : base.HistoryReach();

    /// <inheritdoc />
    /// <remarks>Always: its times are local clock time whatever <see cref="BaseConnectorConfiguration.TimezoneOffset"/> says.</remarks>
    public override DateTime? TimelineReadFrom(DateTime now) => GlookoConnectorService.FullWalkStart(now);
}
