namespace Nocturne.Infrastructure.Data.Configuration;

/// <summary>
/// What the API does with the database when it starts (<c>PostgreSql:StartupMigrations</c>).
/// </summary>
public enum StartupMigrations
{
    /// <summary>
    /// Applies the pending migrations, then the reconcilers and data passes that follow them. One
    /// instance, stopped before the next starts, needs nothing else.
    /// </summary>
    Apply,

    /// <summary>
    /// Applies nothing and refuses to start while a migration is pending. The operator runs the
    /// image's <c>migrate</c> command as its own step first, so an update can start the new
    /// version while the previous one still serves, and a migration that fails leaves that one
    /// serving.
    /// </summary>
    Verify,
}
