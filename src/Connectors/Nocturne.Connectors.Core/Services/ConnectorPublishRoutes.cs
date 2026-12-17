using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Which resume watermark a route's broadcast origin is read from. <see cref="Activity"/> reads
///     the source's latest activity span, heart rate or step, so body weight, which that watermark
///     does not cover, shares it. <see cref="Live"/> is for routes that never resolve one: a category
///     with no broadcast yet, or a publisher member that takes no origin or does not act on it.
/// </summary>
internal enum PublishOriginFamily
{
    Glucose,
    Treatment,
    Device,
    Activity,
    Live,
}

/// <summary>
///     How one record type reaches the publisher. <see cref="DataTypes"/> lists the sync data types
///     the record type may be gated and counted under; the first is the default. An empty list
///     means the record type is published only through the batch and direct entry points.
/// </summary>
internal abstract class PublishRoute
{
    protected PublishRoute(Type recordType, SyncDataType[] dataTypes, PublishOriginFamily origin)
    {
        RecordType = recordType;
        DataTypes = dataTypes;
        Origin = origin;
    }

    public Type RecordType { get; }

    public IReadOnlyList<SyncDataType> DataTypes { get; }

    public SyncDataType DefaultDataType =>
        DataTypes.Count > 0
            ? DataTypes[0]
            : throw new InvalidOperationException(
                $"{RecordType.Name} has no sync data type, so it publishes only by route, not counted.");

    public PublishOriginFamily Origin { get; }
}

internal class PublishRoute<T> : PublishRoute where T : class
{
    public PublishRoute(
        SyncDataType[] dataTypes,
        PublishOriginFamily origin,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>> publish,
        Action<T, BaseConnectorConfiguration>? prepare = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<int?>>? publishRecent = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, CancellationToken, Task<bool>>? redate = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? publishRecorrection = null)
        : base(typeof(T), dataTypes, origin)
    {
        Redate = redate;
        PublishRecorrection = publishRecorrection;
        Publish = publish;
        Prepare = prepare;
        PublishRecent = publishRecent;
    }

    public Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>> Publish { get; }

    /// <summary>Returns how many records were written, or null when the publish failed.</summary>
    public Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<int?>>? PublishRecent { get; }

    /// <summary>
    ///     Moves the stored rows a publish of the record type skips, because only their legacy id is set, to
    ///     the times the records read. Null for a type whose publish upserts on a key every record carries.
    /// </summary>
    public Func<IConnectorPublisher, IEnumerable<T>, string, CancellationToken, Task<bool>>? Redate { get; }

    /// <summary>
    ///     The publish of a run that re-corrects, for a type whose ordinary publish deletes stored rows the
    ///     batch does not carry. A re-correction moves and inserts, and deletes nothing. Null when the
    ///     ordinary publish deletes nothing.
    /// </summary>
    public Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? PublishRecorrection { get; }

    /// <summary>Runs on each record before it is published, for what only the connector's config knows.</summary>
    public Action<T, BaseConnectorConfiguration>? Prepare { get; }
}

/// <summary>
///     A route whose publisher member hands back a result a caller needs. <see cref="PublishRoute{T}.Publish"/>
///     reports a null result as a failed publish.
/// </summary>
internal sealed class PublishRoute<T, TResult> : PublishRoute<T>
    where T : class
    where TResult : class
{
    public PublishRoute(
        SyncDataType[] dataTypes,
        PublishOriginFamily origin,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<TResult?>> publishForResult)
        : base(dataTypes, origin,
            async (p, r, s, o, ct) => await publishForResult(p, r, s, o, ct) is not null)
    {
        PublishForResult = publishForResult;
    }

    public Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<TResult?>> PublishForResult { get; }
}

/// <summary>
///     The one place a record type is paired with its <see cref="SyncDataType"/>, its origin family
///     and its publisher member. A record type with no entry here cannot be published.
/// </summary>
internal static class PublishRoutes
{
    private static readonly Dictionary<Type, PublishRoute> Table = Build(
        Route<Entry>([SyncDataType.Glucose], PublishOriginFamily.Glucose,
            (p, r, s, o, ct) => p.Glucose.PublishEntriesAsync(r, s, o, ct),
            publishRecent: (p, r, s, o, ct) => p.Glucose.PublishRecentEntriesAsync(r, s, o, ct)),
        Route<SensorGlucose>([SyncDataType.Glucose], PublishOriginFamily.Glucose,
            (p, r, s, o, ct) => p.Glucose.PublishSensorGlucoseAsync(r, s, o, ct),
            prepare: (record, config) =>
            {
                record.GlucoseProcessing = config.GlucoseProcessing;
                record.SmoothedMgdl ??= config.GlucoseProcessing == GlucoseProcessing.Smoothed ? record.Mgdl : null;
            }),
        Route<Treatment>([], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishTreatmentsAsync(r, s, o, ct),
            publishRecent: (p, r, s, o, ct) => p.Treatments.PublishRecentTreatmentsAsync(r, s, o, ct)),
        Route<Bolus>([SyncDataType.Boluses], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishBolusesAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateBolusesAsync(r, s, ct)),
        Route<CarbIntake>([SyncDataType.CarbIntake], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishCarbIntakesAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateCarbIntakesAsync(r, s, ct)),
        Route<BGCheck>([SyncDataType.ManualBG], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishBGChecksAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateBGChecksAsync(r, s, ct)),
        Route<BolusCalculation>([SyncDataType.BolusCalculations], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishBolusCalculationsAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateBolusCalculationsAsync(r, s, ct)),
        Route<TempBasal>([SyncDataType.TempBasals, SyncDataType.StateSpans], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishTempBasalsAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateTempBasalsAsync(r, s, ct),
            publishRecorrection: (p, r, s, o, ct) => p.Treatments.PublishTempBasalsAsync(r, s, o, ct, reconcile: false)),
        Route<BasalInjection>([SyncDataType.BasalInjections], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Treatments.PublishBasalInjectionsAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Treatments.RedateBasalInjectionsAsync(r, s, ct)),
        Route<Note>([SyncDataType.Notes], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Metadata.PublishNotesAsync(r, s, o, ct)),
        Route<DeviceStatus>([SyncDataType.DeviceStatus], PublishOriginFamily.Device,
            (p, r, s, o, ct) => p.Device.PublishDeviceStatusAsync(r, s, o, ct),
            publishRecent: (p, r, s, o, ct) => p.Device.PublishRecentDeviceStatusAsync(r, s, o, ct)),
        Route<PatientDevice>([], PublishOriginFamily.Device,
            (p, r, s, o, ct) => p.Device.PublishPatientDevicesAsync(r, s, o, ct)),
        Route<DeviceEvent>([SyncDataType.DeviceEvents], PublishOriginFamily.Treatment,
            (p, r, s, o, ct) => p.Device.PublishDeviceEventsAsync(r, s, o, ct),
            redate: (p, r, s, ct) => p.Device.RedateDeviceEventsAsync(r, s, ct)),
        // System events have no sync data type of their own.
        Route<SystemEvent>([SyncDataType.DeviceEvents], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishSystemEventsAsync(r, s, o, ct)),
        Route<Profile>([SyncDataType.Profiles], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishProfilesAsync(r, s, o, ct)),
        Route<Food>([SyncDataType.Food], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishFoodAsync(r, s, o, ct)),
        ResultRoute<ConnectorFoodEntryImport, IReadOnlyList<ConnectorFoodEntry>>([SyncDataType.Food], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishConnectorFoodEntriesAsync(r, s, o, ct)),
        Route<Activity>([SyncDataType.Activity], PublishOriginFamily.Activity,
            (p, r, s, o, ct) => p.Metadata.PublishActivityAsync(r, s, o, ct),
            publishRecent: (p, r, s, o, ct) => p.Metadata.PublishRecentActivityAsync(r, s, o, ct)),
        Route<StateSpan>([SyncDataType.StateSpans], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishStateSpansAsync(r, s, o, ct)),
        // Profile activations replace the Profile spans, which gated under StateSpans.
        Route<ProfileActivation>([SyncDataType.StateSpans], PublishOriginFamily.Live,
            (p, r, s, o, ct) => p.Metadata.PublishProfileActivationsAsync(r, s, o, ct)),
        Route<BodyWeight>([SyncDataType.BodyWeight], PublishOriginFamily.Activity,
            (p, r, s, o, ct) => p.Metadata.PublishBodyWeightsAsync(r, s, o, ct)),
        Route<StepCount>([SyncDataType.Steps], PublishOriginFamily.Activity,
            (p, r, s, o, ct) => p.Metadata.PublishStepCountsAsync(r, s, o, ct)),
        Route<HeartRate>([SyncDataType.HeartRate], PublishOriginFamily.Activity,
            (p, r, s, o, ct) => p.Metadata.PublishHeartRatesAsync(r, s, o, ct)),
        Route<SleepSession>([SyncDataType.Sleep], PublishOriginFamily.Live,
            (p, r, s, _, ct) => p.Metadata.PublishSleepSessionsAsync(r, s, ct)));

    public static IReadOnlyCollection<PublishRoute> All => Table.Values;

    /// <exception cref="InvalidOperationException">No route publishes <typeparamref name="T"/>.</exception>
    public static PublishRoute<T> For<T>() where T : class =>
        Table.TryGetValue(typeof(T), out var route)
            ? (PublishRoute<T>)route
            : throw new InvalidOperationException(
                $"{typeof(T).Name} has no publish route. Add it to {nameof(PublishRoutes)}.");

    /// <exception cref="InvalidOperationException">The route for <typeparamref name="T"/> returns no result.</exception>
    public static PublishRoute<T, TResult> ForResult<T, TResult>() where T : class where TResult : class =>
        For<T>() as PublishRoute<T, TResult>
        ?? throw new InvalidOperationException(
            $"{typeof(T).Name} has no route returning {typeof(TResult).Name}.");

    private static PublishRoute Route<T>(
        SyncDataType[] dataTypes,
        PublishOriginFamily origin,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>> publish,
        Action<T, BaseConnectorConfiguration>? prepare = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<int?>>? publishRecent = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, CancellationToken, Task<bool>>? redate = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? publishRecorrection = null)
        where T : class =>
        new PublishRoute<T>(dataTypes, origin, publish, prepare, publishRecent, redate, publishRecorrection);

    private static PublishRoute ResultRoute<T, TResult>(
        SyncDataType[] dataTypes,
        PublishOriginFamily origin,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<TResult?>> publish)
        where T : class where TResult : class =>
        new PublishRoute<T, TResult>(dataTypes, origin, publish);

    private static Dictionary<Type, PublishRoute> Build(params PublishRoute[] routes) =>
        routes.ToDictionary(route => route.RecordType);
}
