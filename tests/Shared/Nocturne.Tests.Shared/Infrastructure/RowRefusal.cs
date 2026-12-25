namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Makes PostgreSQL refuse a write of one row, inside whatever transaction makes it, until it is disposed. A
/// test that proves writes share a commit refuses one of them and looks for the others.
/// </summary>
public sealed class RowRefusal : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly string _name;

    private RowRefusal(string connectionString, string name) => (_connectionString, _name) = (connectionString, name);

    /// <param name="migratorConnectionString">The role that owns the table.</param>
    /// <param name="operation"><c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c>.</param>
    /// <param name="table">The table written.</param>
    /// <param name="when">The rows refused, as a trigger's <c>WHEN</c> over <c>NEW</c> or <c>OLD</c>.</param>
    /// <param name="sqlState">The error code of the refusal; by default the one of a plain <c>RAISE EXCEPTION</c>.</param>
    public static async Task<RowRefusal> OfAsync(
        string migratorConnectionString, string operation, string table, string when, string sqlState = "P0001")
    {
        var name = $"refuse_{Guid.NewGuid():N}";
        await NpgsqlTestCommands.ExecuteAsync(
            migratorConnectionString,
            $"""
            CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $refuse$
            BEGIN
                RAISE EXCEPTION 'refused by the test' USING ERRCODE = '{sqlState}';
            END
            $refuse$;
            CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW WHEN ({when}) EXECUTE FUNCTION {name}();
            """);
        return new RowRefusal(migratorConnectionString, name);
    }

    /// <summary>Refuses the <c>subject_deleted</c> row of <paramref name="subjectId"/>.</summary>
    public static Task<RowRefusal> OfSubjectDeletedAsync(string migratorConnectionString, Guid subjectId) =>
        OfAsync(
            migratorConnectionString, "INSERT", "auth_audit_log",
            $"NEW.event_type = 'subject_deleted' AND NEW.target_subject_id = '{subjectId}'");

    public async ValueTask DisposeAsync() =>
        await NpgsqlTestCommands.ExecuteAsync(_connectionString, $"DROP FUNCTION {_name}() CASCADE");
}
