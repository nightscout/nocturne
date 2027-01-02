namespace Nocturne.API.Services.Migration;

/// <summary>
/// The migration source the instance's settings name (<c>MIGRATION_MODE</c>, <c>MIGRATION_NS_URL</c>,
/// <c>MIGRATION_NS_API_SECRET</c>, <c>MIGRATION_MONGO_*</c>). It is the operator's, and it holds
/// credentials (the URL can carry one in its query), so only a caller with standing over the instance
/// (<see cref="Auth.InstanceStanding.HeldByAsync"/>) is told of it or may import from it, and no
/// answer or log holds a credential of it.
/// </summary>
internal sealed record ConfiguredMigrationSource(
    MigrationMode Mode,
    string? NightscoutUrl,
    string? NightscoutApiSecret,
    string? MongoConnectionString,
    string? MongoDatabaseName)
{
    /// <summary>
    /// The source <paramref name="configuration"/> names, or null when <c>MIGRATION_MODE</c> is unset.
    /// A setting of only spaces is unset.
    /// </summary>
    public static ConfiguredMigrationSource? Read(IConfiguration configuration)
    {
        string? Setting(string name) => MigrationSourceFields.OrNull(configuration[name]);

        if (Setting("MIGRATION_MODE") is not { } mode)
            return null;

        return new ConfiguredMigrationSource(
            mode.Equals("MongoDb", StringComparison.OrdinalIgnoreCase) ? MigrationMode.MongoDb : MigrationMode.Api,
            Setting("MIGRATION_NS_URL"),
            Setting("MIGRATION_NS_API_SECRET"),
            Setting("MIGRATION_MONGO_CONNECTION_STRING"),
            Setting("MIGRATION_MONGO_DATABASE_NAME"));
    }

    /// <summary>
    /// <paramref name="requested"/> with its blank fields filled from these settings. A stored
    /// credential goes only where the settings point it: the secret to the configured URL, never to a
    /// typed one even if it is the same, and the connection string to the configured database. A
    /// request that names another database is left with no connection string.
    /// </summary>
    public MigrationSourceFields Fill(MigrationSourceFields requested)
    {
        if (requested.Mode == MigrationMode.Api)
        {
            return requested.NightscoutUrl is null && NightscoutUrl is not null
                ? requested with
                {
                    NightscoutUrl = NightscoutUrl,
                    NightscoutApiSecret = requested.NightscoutApiSecret ?? NightscoutApiSecret,
                }
                : requested;
        }

        var databaseAllowed = MongoDatabaseName is null
            || requested.MongoDatabaseName is null
            || requested.MongoDatabaseName == MongoDatabaseName;

        return requested.MongoConnectionString is null && MongoConnectionString is not null && databaseAllowed
            ? requested with
            {
                MongoConnectionString = MongoConnectionString,
                MongoDatabaseName = requested.MongoDatabaseName ?? MongoDatabaseName,
            }
            : requested;
    }
}
