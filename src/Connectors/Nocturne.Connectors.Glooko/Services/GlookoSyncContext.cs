using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     One sync run's working state: the tenant's configuration, the Glooko session that run
///     authenticated with, and the mappers bound to that configuration's time mapping. Created in
///     the sync entry point and threaded through every helper, so a connector instance reached by
///     two overlapping runs cannot serve one tenant's session, patient code or timezone timeline
///     to another tenant's requests.
/// </summary>
internal sealed class GlookoSyncContext
{
    internal GlookoSyncContext(GlookoConnectorConfiguration config, string connectorSource, ILogger logger, TimeProvider clock)
    {
        Config = config;
        TimeMapper = new GlookoTimeMapper(config, logger);
        SensorGlucoseMapper = new GlookoSensorGlucoseMapper(config, connectorSource, TimeMapper, logger);
        V4TreatmentMapper = new GlookoV4TreatmentMapper(connectorSource, TimeMapper, logger);
        StateSpanMapper = new GlookoStateSpanMapper(connectorSource, TimeMapper, logger);
        TempBasalMapper = new GlookoTempBasalMapper(connectorSource, TimeMapper, logger);
        SystemEventMapper = new GlookoSystemEventMapper(connectorSource, TimeMapper, logger);
        ProfileMapper = new GlookoProfileMapper(connectorSource, logger);
        PumpEventMapper = new GlookoPumpEventMapper(connectorSource, TimeMapper, logger);
        DeviceMapper = new GlookoDeviceMapper(connectorSource, TimeMapper, logger, clock);
        NoteMapper = new GlookoNoteMapper(connectorSource, TimeMapper, logger);
        ActivityMapper = new GlookoActivityMapper(connectorSource, TimeMapper, logger);
        BodyWeightMapper = new GlookoBodyWeightMapper(connectorSource, TimeMapper, logger);
        StepCountMapper = new GlookoStepCountMapper(connectorSource, TimeMapper, logger);
        HeartRateMapper = new GlookoHeartRateMapper(connectorSource, TimeMapper, logger);
        SettingsProfileMapper = new GlookoSettingsProfileMapper(connectorSource, logger, clock);
        ClockCheck = new GlookoClockCheck(TimeMapper);
        RepeatedHourCheck = new GlookoRepeatedHourCheck(TimeMapper);
    }

    internal GlookoConnectorConfiguration Config { get; }

    /// <summary>The run's cancellation, for the fetch helpers that take only the context.</summary>
    internal CancellationToken CancellationToken { get; init; }

    internal GlookoTimeMapper TimeMapper { get; }
    internal GlookoSensorGlucoseMapper SensorGlucoseMapper { get; }
    internal GlookoV4TreatmentMapper V4TreatmentMapper { get; }
    internal GlookoStateSpanMapper StateSpanMapper { get; }
    internal GlookoTempBasalMapper TempBasalMapper { get; }
    internal GlookoSystemEventMapper SystemEventMapper { get; }
    internal GlookoProfileMapper ProfileMapper { get; }

    // SSV2-only mappers. They are built here rather than in the SSV2 path so that, like every
    // mapper above, they are bound to this run's time mapping and cannot be shared across tenants.
    internal GlookoPumpEventMapper PumpEventMapper { get; }
    internal GlookoDeviceMapper DeviceMapper { get; }
    internal GlookoNoteMapper NoteMapper { get; }
    internal GlookoActivityMapper ActivityMapper { get; }
    internal GlookoBodyWeightMapper BodyWeightMapper { get; }
    internal GlookoStepCountMapper StepCountMapper { get; }
    internal GlookoHeartRateMapper HeartRateMapper { get; }
    internal GlookoSettingsProfileMapper SettingsProfileMapper { get; }

    /// <summary>Which clock the fields fit that this run read.</summary>
    internal GlookoClockCheck ClockCheck { get; }

    internal GlookoRepeatedHourCheck RepeatedHourCheck { get; }

    /// <summary>Glooko's session cookie, which doubles as this run's auth token. Null until authenticated.</summary>
    internal string? SessionCookie { get; set; }

    internal GlookoUserData? UserData { get; set; }

    /// <summary>
    ///     The region the session signed in on, which every request made with its cookie goes to.
    ///     Null until authenticated.
    /// </summary>
    internal string? Region { get; set; }

    /// <summary>The region this run's requests go to.</summary>
    internal string ServerRegion => Region ?? Config.Server;

    /// <summary>The patient code every patient-scoped Glooko URL is built from.</summary>
    internal string? PatientCode => UserData?.GlookoCode;

    /// <summary>
    ///     The SSV2 resume cursors this run's scans reached, by resource, awaiting the publish of the
    ///     records fetched under them, each with the keys it is stored under.
    /// </summary>
    internal Dictionary<string, (GlookoSsv2Cursor Cursor, IReadOnlyList<string> Keys)> PendingSsv2Cursors { get; } =
        new(StringComparer.Ordinal);

    /// <summary>Whether this SSV2 pass reads on from the stored cursors, rather than a range.</summary>
    internal bool ReadsFromCursors { get; set; }

    /// <summary>The SSV2 feeds this run is done with, across its passes.</summary>
    internal GlookoSettledFeeds SettledFeeds { get; } = new();

    /// <summary>
    ///     The SSV2 feeds this run read only in part, by resource, across its passes: Glooko had more records and gave
    ///     no cursor to read them from.
    /// </summary>
    internal HashSet<string> CutOffFeeds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether pump modes Glooko did not give are all that was not read in the run. They are no reason to read the other feeds
    ///     in a new zone again, and a graph that always refuses would have every run do so.
    /// </summary>
    internal bool OnlyPumpModesUnread { get; set; }

    /// <summary>
    ///     Which pump modes this run reads (<see cref="GlookoConnectorService"/>), chosen once: a pass that starts again
    ///     finds the attempt of the first one already recorded.
    /// </summary>
    internal GlookoWindowTier? PumpModeTier { get; set; }

    /// <summary>
    ///     The V2 and SSV2 feeds the current batch read to their last record, by path. Each batch starts it empty,
    ///     so a feed it does not read counts as short.
    /// </summary>
    internal HashSet<string> FeedsReadInFull { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     The SSV2 feeds the current pass reads on from a stored cursor, by resource. Even when read to its last
    ///     record, such a feed gives only what changed.
    /// </summary>
    internal HashSet<string> FeedsReadFromCursor { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     The SSV2 feeds the current pass reads for a type that is behind: records of a long time ago, which are no news.
    /// </summary>
    internal HashSet<string> FeedsCatchingUp { get; } = new(StringComparer.Ordinal);

    /// <summary>The foods and meals this run read, but for those of a pass that starts again.</summary>
    internal GlookoFoodCounts FoodCounts { get; set; } = new();

    /// <summary>The V3 basal series this run has already warned are missing.</summary>
    internal HashSet<string> MissingSeriesWarned { get; } = new(StringComparer.Ordinal);

    /// <summary>How the V3 bolus doses of this pass were read, one entry per series and chunk.</summary>
    internal List<GlookoV3BolusDoses> V3BolusDoses { get; } = [];

    /// <summary>The stored boluses this pass gave the amount Glooko changed them to.</summary>
    internal int ReplacedBoluses { get; set; }

    /// <summary>The stored carb intakes this pass changed with their boluses.</summary>
    internal int ReplacedCarbs { get; set; }

    /// <summary>The stored basals of a pen this pass gave the amount Glooko changed them to.</summary>
    internal int ReplacedBasals { get; set; }

    /// <summary>The stored boluses this pass removed because Glooko now says that they delivered nothing.</summary>
    internal int RemovedBoluses { get; set; }

    /// <summary>Meter units from the V3 profile; fetched once per run.</summary>
    internal string? MeterUnits { get; set; }

    /// <summary>The account's home timezone from the V3 profile; seeds the timeline origin.</summary>
    internal string? Timezone { get; set; }

    /// <summary>
    ///     The V2 and SSV2 feeds that failed in the current batch, by path. Each batch starts it empty.
    /// </summary>
    internal HashSet<string> FailedFeeds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     The profile zones this run reads times in, while it reads CGM readings again that may be stored at
    ///     another hour (<see cref="GlookoConstants.GlucoseWalkZonesKey"/>); else null.
    /// </summary>
    internal IReadOnlyList<ConnectorProfileZone>? UnwalkedGlucoseZones { get; set; }

    /// <summary>
    ///     The profile zones this run reads times in, while stored rows of any type may be at another hour
    ///     (<see cref="GlookoConstants.RecordWalkZonesKey"/>, <see cref="GlookoConstants.Ssv2ReadZonesKey"/>);
    ///     else null.
    /// </summary>
    internal IReadOnlyList<ConnectorProfileZone>? UnwalkedRecordZones { get; set; }

    /// <summary>
    ///     Whether the current chunk (for SSV2, the pass) stores no insulin, because its stored insulin could not
    ///     all be moved: a reader would see boluses and basals on two clocks.
    /// </summary>
    internal bool InsulinHeld { get; set; }

    /// <summary>
    ///     Whether some stored insulin of a synced type was not moved, so the zones do not count as walked
    ///     (<see cref="UnwalkedRecordZones"/>).
    /// </summary>
    internal bool InsulinLeftBehind { get; set; }

    /// <summary>
    ///     Drops everything Glooko told this run about the account — the session and the profile
    ///     values resolved through it — so a 403 recovery re-authenticates and re-resolves from
    ///     scratch rather than reusing a patient code or home zone tied to the stale session.
    /// </summary>
    internal void ClearSessionAndProfile()
    {
        SessionCookie = null;
        UserData = null;
        Region = null;
        MeterUnits = null;
        Timezone = null;
    }
}
