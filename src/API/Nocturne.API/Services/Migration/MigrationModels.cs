using System.Text.Json.Serialization;
using Nocturne.Connectors.Core.Models;

namespace Nocturne.API.Services.Migration;

/// <summary>
/// Enumerates the modes for data migration
/// </summary>
public enum MigrationMode
{
    /// <summary>
    /// Migrate data via Nightscout REST API
    /// </summary>
    Api,

    /// <summary>
    /// Migrate data directly from MongoDB
    /// </summary>
    MongoDb
}

/// <summary>
/// Lifecycle state of a <see cref="MigrationJobInfo"/>.
/// Transitions are: Pending → Running → Completed|Failed, or a live state → Cancelled.
/// </summary>
public enum MigrationJobState
{
    /// <summary>Job has been created and is waiting to start.</summary>
    Pending = 0,
    /// <summary>Data is actively being transferred.</summary>
    Running = 2,
    /// <summary>All requested collections have been migrated successfully.</summary>
    Completed = 3,
    /// <summary>Migration terminated due to an unrecoverable error. The cause is in the server log.</summary>
    Failed = 4,
    /// <summary>Migration was explicitly stopped by the user before completion.</summary>
    Cancelled = 5,
    /// <summary>
    /// The API restarted while the migration was running, under a version that could not resume it;
    /// the work did not complete and must be re-run.
    /// </summary>
    Interrupted = 6
}

/// <summary>What a live migration job is doing.</summary>
public enum MigrationPhase
{
    /// <summary>Reaching the source.</summary>
    Connecting = 0,
    /// <summary>Asking the source how many documents each collection holds.</summary>
    Counting = 1,
    /// <summary>Pulling <see cref="MigrationJobStatus.CurrentCollection"/>.</summary>
    Importing = 2,
}

/// <summary>
/// The one definition of which <see cref="MigrationJobState"/> values mean a job is in flight.
/// </summary>
public static class MigrationJobStates
{
    /// <summary>The live states, by name as persisted in the migration run record.</summary>
    public static IReadOnlyList<string> LiveNames { get; } =
        Enum.GetValues<MigrationJobState>().Where(IsLive).Select(s => s.ToString()).ToArray();

    /// <summary>Whether a job in this state is pending or running, so has more to do and can still be cancelled.</summary>
    public static bool IsLive(this MigrationJobState state) =>
        state is MigrationJobState.Pending or MigrationJobState.Running;
}

/// <summary>
/// A migration start was refused because the tenant already has a job in flight. The running
/// job's id is carried so the caller can point the person at it.
/// </summary>
public sealed class MigrationAlreadyRunningException(Guid jobId)
    : InvalidOperationException($"A migration is already running for this tenant (job {jobId}).")
{
    /// <summary>The job that already holds the tenant's migration slot.</summary>
    public Guid JobId { get; } = jobId;
}

/// <summary>The fields of a start or a test request that name its source; a blank one is null.</summary>
public sealed record MigrationSourceFields
{
    public MigrationSourceFields(
        MigrationMode mode,
        string? nightscoutUrl,
        string? nightscoutApiSecret,
        string? mongoConnectionString,
        string? mongoDatabaseName)
    {
        Mode = mode;
        NightscoutUrl = OrNull(nightscoutUrl);
        NightscoutApiSecret = OrNull(nightscoutApiSecret);
        MongoConnectionString = OrNull(mongoConnectionString);
        MongoDatabaseName = OrNull(mongoDatabaseName);
    }

    public MigrationMode Mode { get; }
    public string? NightscoutUrl { get; init; }
    public string? NightscoutApiSecret { get; init; }
    public string? MongoConnectionString { get; init; }
    public string? MongoDatabaseName { get; init; }

    /// <summary>Whether the request leaves open where to read, which only the configured source can fill.</summary>
    public bool NamesNoSource =>
        Mode == MigrationMode.Api ? NightscoutUrl is null : MongoConnectionString is null;

    public static MigrationSourceFields Of(StartMigrationRequest request) => new(
        request.Mode, request.NightscoutUrl, request.NightscoutApiSecret, request.MongoConnectionString, request.MongoDatabaseName);

    public static MigrationSourceFields Of(TestMigrationConnectionRequest request) => new(
        request.Mode, request.NightscoutUrl, request.NightscoutApiSecret, request.MongoConnectionString, request.MongoDatabaseName);

    internal static string? OrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// Parameters for starting a new data migration from Nightscout or MongoDB.
/// </summary>
public record StartMigrationRequest
{
    /// <summary>
    /// Migration mode (API or MongoDB)
    /// </summary>
    public MigrationMode Mode { get; init; }

    /// <summary>
    /// Nightscout URL (for API mode). If it is blank, the server's configured source is read for a
    /// caller who may use it: a platform admin, or a caller on the only site of the server.
    /// </summary>
    public string? NightscoutUrl { get; init; }

    /// <summary>
    /// Nightscout API secret (for API mode). If it is blank beside a blank URL, the configured secret
    /// is sent to the configured URL. Beside a typed URL, blank means no secret.
    /// </summary>
    public string? NightscoutApiSecret { get; init; }

    /// <summary>
    /// MongoDB connection string (for MongoDB mode). If it is blank, the configured one is used for a
    /// caller who may use the configured source, with the configured database only.
    /// </summary>
    public string? MongoConnectionString { get; init; }

    /// <summary>
    /// MongoDB database name (for MongoDB mode). It can be blank only when the configured connection
    /// string is used and the settings name a database.
    /// </summary>
    public string? MongoDatabaseName { get; init; }

    /// <summary>
    /// Collections to migrate. Empty means all.
    /// </summary>
    public List<string> Collections { get; init; } = [];

    /// <summary>
    /// Start date for migration (optional)
    /// </summary>
    public DateTime? StartDate { get; init; }

    /// <summary>
    /// End date for migration (optional)
    /// </summary>
    public DateTime? EndDate { get; init; }

    /// <summary>
    /// The types whose switch is off at the connector the import was started from: none for an import of its own, which
    /// stores everything. Only the server sets it.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<SyncDataType> SwitchedOff { get; init; } = [];
}

/// <summary>
/// Information about a migration job
/// </summary>
public record MigrationJobInfo
{
    public required Guid Id { get; init; }
    public required MigrationMode Mode { get; init; }
    public required DateTime CreatedAt { get; init; }
    public string? SourceDescription { get; init; }

    /// <summary>
    /// Whether the run read the Nightscout site that the connector has now. Only the history says it. Null when the
    /// connector has no address, and for a MongoDB run, which names no site. <see cref="SourceDescription"/> cannot tell: it leaves out the path, so two
    /// sites on one host read the same.
    /// </summary>
    public bool? IsFromSavedNightscout { get; init; }

    public MigrationJobState State { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }

    /// <summary>
    /// Whether the run failed or a collection failed. A run that only skipped a collection is
    /// not a fault: a read-only API secret cannot list sign-ins, which is the ordinary setup.
    /// For a completed run, <see cref="HasUnimportedCollections"/> is true whether a collection
    /// failed or was only skipped.
    /// </summary>
    public bool HasFailures { get; init; }

    /// <summary>
    /// Whether a completed run ended with a collection failed, skipped or not attempted. False for
    /// a run in any other state.
    /// </summary>
    public bool HasUnimportedCollections { get; init; }

    /// <summary>
    /// Why a failed run ended, or <see langword="null"/> when it stored no cause. A run can fail before it reaches
    /// any collection, so no <see cref="Migration.CollectionProgress.FailureCause"/> need say it.
    /// </summary>
    public MigrationFailureCause? FailureCause { get; init; }

    /// <summary>How many documents Nocturne took in, over all collections of the run.</summary>
    public long DocumentsMigrated { get; init; }

    /// <summary>How many documents the run could not import, over all its collections.</summary>
    public long DocumentsFailed { get; init; }
}


/// <summary>
/// Real-time progress snapshot for a running <see cref="MigrationJobInfo"/>.
/// <see cref="EstimatedTimeRemaining"/> is <see langword="null"/> until enough records have
/// been processed to project a completion time.
/// </summary>
public record MigrationJobStatus
{
    public required Guid JobId { get; init; }
    public required MigrationJobState State { get; init; }
    public required double ProgressPercentage { get; init; }
    public string? CurrentOperation { get; init; }

    /// <summary>What the job is doing, or <see langword="null"/> once it has ended.</summary>
    public MigrationPhase? Phase { get; init; }

    /// <summary>
    /// The key in <see cref="CollectionProgress"/> of the collection being pulled, or
    /// <see langword="null"/> when none is.
    /// </summary>
    public string? CurrentCollection { get; init; }

    public DateTime StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
    public TimeSpan? EstimatedTimeRemaining { get; init; }

    /// <inheritdoc cref="MigrationJobInfo.HasFailures"/>
    public bool HasFailures { get; init; }

    /// <inheritdoc cref="MigrationJobInfo.HasUnimportedCollections"/>
    public bool HasUnimportedCollections { get; init; }

    /// <inheritdoc cref="MigrationJobInfo.FailureCause"/>
    public MigrationFailureCause? FailureCause { get; init; }

    /// <summary>
    /// Whether the newest part of the range has been read from every collection, so the app has
    /// current data to show while a live run reads the older history. A Nightscout API run reads
    /// that part first; a MongoDB run reads each collection whole, so it says this only once it
    /// has completed.
    /// </summary>
    public bool RecentDataReady { get; init; }

    public Dictionary<string, CollectionProgress> CollectionProgress { get; init; } = [];
}

/// <summary>
/// Progress for a specific collection
/// </summary>
public record CollectionProgress
{
    public required string CollectionName { get; init; }

    /// <summary>
    /// Documents the collection is expected to hold: the source's count while it is in flight, 0
    /// while the source has given none, and what the source served once it is complete.
    /// </summary>
    public long TotalDocuments { get; init; }

    /// <summary>
    /// Documents Nocturne took in. Excludes <see cref="DocumentsSkippedUnsupported"/>,
    /// <see cref="DocumentsSkippedEmptyDose"/>, <see cref="DocumentsSkippedUnreadDose"/>,
    /// <see cref="DocumentsSkippedDeleted"/> and <see cref="DocumentsSkippedUndated"/>.
    /// </summary>
    public long DocumentsMigrated { get; init; }

    public long DocumentsFailed { get; init; }

    /// <summary>
    /// Documents of a kind Nocturne does not store, so nothing was written for them.
    /// </summary>
    public long DocumentsSkippedUnsupported { get; init; }

    /// <summary>
    /// Doses that name neither insulin nor carbohydrates and nothing else to store, so nothing was written for
    /// them. A dose that names an insulin of zero is stored.
    /// </summary>
    public long DocumentsSkippedEmptyDose { get; init; }

    /// <summary>
    /// Treatments with nothing else to store than a dose that could not be read. Each is one of
    /// <see cref="DosesNotTaken"/>.
    /// </summary>
    public long DocumentsSkippedUnreadDose { get; init; }

    /// <summary>
    /// Treatments that hold a dose Nocturne could not read (<see cref="Nocturne.Core.Models.Treatment.UnreadDoses"/>), whether or not
    /// another part of them, such as the carbs of a meal, was stored.
    /// </summary>
    public long DosesNotTaken { get; init; }

    /// <summary>
    /// Documents whose one record was not written because the user had deleted it. Only a collection
    /// whose documents each become a single record can say this; elsewhere see
    /// <see cref="RecordsSkippedDeleted"/>.
    /// </summary>
    public long DocumentsSkippedDeleted { get; init; }

    /// <summary>
    /// Documents that carry no time of their own, so nothing was written for them: an import does not
    /// date a record by when it arrived.
    /// </summary>
    public long DocumentsSkippedUndated { get; init; }

    /// <summary>
    /// Documents that need no further work: migrated or skipped. What the collection's progress is
    /// measured by.
    /// </summary>
    public long DocumentsProcessed =>
        DocumentsMigrated + DocumentsSkippedUnsupported + DocumentsSkippedEmptyDose + DocumentsSkippedUnreadDose
        + DocumentsSkippedDeleted + DocumentsSkippedUndated;

    /// <summary>
    /// <see cref="DocumentsProcessed"/> as a share of <see cref="TotalDocuments"/>; a finished
    /// collection whose total was never known reads 100.
    /// </summary>
    public double ProgressPercentage => TotalDocuments > 0
        ? Math.Min(100, (double)DocumentsProcessed / TotalDocuments * 100)
        : IsComplete ? 100 : 0;

    /// <summary>
    /// Records this collection's documents were written or updated as. A document can become
    /// several records, and one Nocturne already held unchanged may not be counted, so this is not
    /// comparable with the document counts.
    /// </summary>
    public long RecordsStored { get; init; }

    /// <summary>
    /// Records not written because the user had deleted them, so a re-import does not bring them
    /// back. Counted in records rather than documents: one treatment can hold several records.
    /// </summary>
    public long RecordsSkippedDeleted { get; init; }

    public bool IsComplete { get; init; }

    /// <summary>
    /// Why this collection stopped short or lost documents that a new import can store, or
    /// <see langword="null"/> when it did neither. A collection can end complete and failed at the
    /// same time: <see cref="IsComplete"/> only means nothing more will be attempted for it. The
    /// text of the failure is in the server log, not here.
    /// </summary>
    public MigrationFailureCause? FailureCause { get; init; }

    /// <summary>
    /// Why this collection was passed over, or <see langword="null"/> when it was attempted.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="FailureCause"/> because a skip is a property of the source's
    /// configuration rather than a fault: a read-only API secret is refused by Nightscout's admin
    /// routes and is otherwise perfectly good, and that is the ordinary case, not an incident.
    /// Counting it as a failure would put a warning on every run of a healthy site.
    /// </remarks>
    public MigrationSkipCause? SkipCause { get; init; }
}

/// <summary>Why a collection was passed over without an attempt.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationSkipCause>))]
public enum MigrationSkipCause
{
    /// <summary>A run stored this before it kept a cause.</summary>
    Unknown = 0,

    /// <summary>Listing the people and devices that can sign in needs an admin API secret.</summary>
    NeedsAdminSecret = 1,

    /// <summary>The source has no profile to hand over.</summary>
    NoProfileEndpoint = 2,

    /// <summary>The collection cannot be imported from MongoDB.</summary>
    NotInMongoMode = 3,
}

/// <summary>
/// What went wrong when reading from the source, at the granularity the person running the import
/// can act on. The cause decides whether one collection failed or the whole run cannot proceed:
/// a rejected secret or an unreachable host will repeat for every remaining collection, whereas
/// one collection answering an error status says nothing about the next.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationFailureCause>))]
public enum MigrationFailureCause
{
    /// <summary>The source answered 401 or 403.</summary>
    ApiSecretRejected,

    /// <summary>The request never got an answer: name lookup, connection or timeout failure.</summary>
    Unreachable,

    /// <summary>
    /// Nocturne did not send the request, and every later request to the source is refused the same
    /// way: a final <see cref="Nocturne.Infrastructure.Outbound.OutboundRefusedException"/>, whose
    /// message says why.
    /// </summary>
    NotSent,

    /// <summary>
    /// The source is on the server's own network, the server has several sites, and no platform administrator
    /// started the import or saved the address.
    /// </summary>
    PrivateAddressNotAllowed,

    /// <summary>The source answered, with a status that is not success.</summary>
    Status,

    /// <summary>The source answered and Nocturne could not use what came back.</summary>
    Internal,

    /// <summary>
    /// The source refused this collection after accepting the API secret for others, so the secret
    /// may not be allowed to read it.
    /// </summary>
    PartialAccess,

    /// <summary>
    /// Whoever started the run is no longer a member, so it may adopt no access token in their name.
    /// </summary>
    StarterRemoved,

    /// <summary>A run stored a failure, or lost a page of documents, before it kept a cause.</summary>
    Unknown,
}

/// <summary>
/// A read from the migration source failed. The message is for the server log; the person running
/// the import sees the sentence <see cref="Cause"/> maps to.
/// </summary>
internal sealed class MigrationSourceException(string message, MigrationFailureCause cause, Exception? inner = null)
    : Exception(message, inner)
{
    public MigrationFailureCause Cause { get; } = cause;

    /// <summary>The status the source answered with, when it answered.</summary>
    public System.Net.HttpStatusCode? StatusCode { get; init; }
}

/// <summary>
/// Request to test a Nightscout connection. A blank field means what it means in
/// <see cref="StartMigrationRequest"/>.
/// </summary>
public record TestMigrationConnectionRequest
{
    public MigrationMode Mode { get; init; }
    public string? NightscoutUrl { get; init; }
    public string? NightscoutApiSecret { get; init; }
    public string? MongoConnectionString { get; init; }
    public string? MongoDatabaseName { get; init; }
}

/// <summary>A start request as the job keeps it, with what only the server may add to it.</summary>
internal sealed record StoredMigrationRequest : StartMigrationRequest
{
    public StoredMigrationRequest()
    {
    }

    public StoredMigrationRequest(StartMigrationRequest request) : base(request)
    {
    }

    /// <summary>The origins the start held the <see cref="Nocturne.Infrastructure.Outbound.PrivateAddressPermit"/> for.</summary>
    public IReadOnlyCollection<string> PermittedOrigins { get; init; } = [];

    /// <summary><see cref="StartMigrationRequest.SwitchedOff"/>, as it is kept.</summary>
    public IReadOnlyList<SyncDataType> StoredSwitchedOff
    {
        get => SwitchedOff;
        init => SwitchedOff = value;
    }
}

/// <summary>Why a migration connection test failed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationConnectionFailure>))]
public enum MigrationConnectionFailure
{
    /// <summary>The test failed and nothing names the cause.</summary>
    Failed,

    /// <summary>The request has no Nightscout URL.</summary>
    NightscoutUrlMissing,

    /// <summary>The Nightscout URL is not an http or https address.</summary>
    NightscoutUrlInvalid,

    /// <summary>The request has no MongoDB connection string.</summary>
    MongoConnectionStringMissing,

    /// <summary>The request has no MongoDB database name.</summary>
    MongoDatabaseNameMissing,

    /// <summary>MongoDB allows no database of that name.</summary>
    MongoDatabaseNameInvalid,

    /// <summary>The MongoDB connection string cannot be read.</summary>
    MongoConnectionStringInvalid,

    /// <summary>The MongoDB connection string asks to sign in as the machine the import runs on.</summary>
    MongoSignInUnsupported,

    /// <summary>Nightscout refused the API secret.</summary>
    ApiSecretRejected,

    /// <summary>Nightscout asked for an API secret and the request had none.</summary>
    ApiSecretMissing,

    /// <summary>Nightscout answered 403, which a firewall, a proxy or the API secret can cause.</summary>
    Refused,

    /// <summary>Nightscout did not answer.</summary>
    Unreachable,

    /// <summary>Nocturne stopped the request before it was sent.</summary>
    NotSent,

    /// <summary>
    /// The address is on the server's own network, the server has several sites, and the caller is no
    /// platform administrator.
    /// </summary>
    PrivateAddressNotAllowed,

    /// <summary>Nightscout answered with an error status.</summary>
    SourceError,
}

/// <summary>
/// Result of testing a migration connection
/// </summary>
public record TestMigrationConnectionResult
{
    public bool IsSuccess { get; init; }

    /// <summary>Why the test failed, or <see langword="null"/> when it passed.</summary>
    public MigrationConnectionFailure? Failure { get; init; }
    public string? SiteName { get; init; }
    public string? Version { get; init; }
    public long? EntryCount { get; init; }
    public long? TreatmentCount { get; init; }
    public List<string> AvailableCollections { get; init; } = [];
}

/// <summary>
/// Auto-start migration configuration discovered from environment variables
/// (<c>MIGRATION_MODE</c>, <c>MIGRATION_NS_URL</c>, <c>MIGRATION_NS_API_SECRET</c>, etc.).
/// Credentials are never returned verbatim; only their presence is indicated via
/// <see cref="HasApiSecret"/> and <see cref="HasMongoConnectionString"/>.
/// </summary>
public record PendingMigrationConfig
{
    /// <summary>
    /// Whether there is a pending migration configuration in env vars
    /// </summary>
    public bool HasPendingConfig { get; init; }

    /// <summary>
    /// Migration mode from MIGRATION_MODE env var
    /// </summary>
    public MigrationMode? Mode { get; init; }

    /// <summary>
    /// <c>MIGRATION_NS_URL</c> in its <c>ConnectorAddress.Shown</c> form, never the URL itself: its
    /// path or query can be the credential. An API-mode request that sends no URL reads the
    /// configured one (<see cref="IMigrationJobService.ResolveSource"/>).
    /// </summary>
    public string? NightscoutUrl { get; init; }

    /// <summary>
    /// Whether MIGRATION_NS_API_SECRET is set beside MIGRATION_NS_URL, the only address it is sent to
    /// (never returns the actual secret)
    /// </summary>
    public bool HasApiSecret { get; init; }

    /// <summary>
    /// Whether MIGRATION_MONGO_CONNECTION_STRING is set (never returns the actual string)
    /// </summary>
    public bool HasMongoConnectionString { get; init; }

    /// <summary>
    /// MongoDB database name from MIGRATION_MONGO_DATABASE_NAME env var
    /// </summary>
    public string? MongoDatabaseName { get; init; }
}

/// <summary>
/// Migration source DTO for API responses
/// </summary>
public record MigrationSourceDto
{
    /// <summary>
    /// Unique identifier for this source
    /// </summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// Migration mode (Api or MongoDb)
    /// </summary>
    public required MigrationMode Mode { get; init; }

    /// <summary>
    /// The Nightscout URL in its <c>ConnectorAddress.Shown</c> form (for API mode)
    /// </summary>
    public string? NightscoutUrl { get; init; }

    /// <summary>
    /// MongoDB database name (for MongoDB mode)
    /// </summary>
    public string? MongoDatabaseName { get; init; }

    /// <summary>
    /// When the last successful migration completed
    /// </summary>
    public DateTime? LastMigrationAt { get; init; }

    /// <summary>
    /// Newest data timestamp migrated (for "since last" default)
    /// </summary>
    public DateTime? LastMigratedDataTimestamp { get; init; }

    /// <summary>
    /// When this source was first added
    /// </summary>
    public DateTime CreatedAt { get; init; }
}

