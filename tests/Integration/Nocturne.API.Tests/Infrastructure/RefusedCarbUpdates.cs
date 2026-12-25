using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Makes PostgreSQL refuse, as a value too long for its column (22001), every update of a carb intake that a
/// condition on <c>OLD</c> and <c>NEW</c> matches, until disposed. An update of a stored carb intake cuts or
/// keeps each text it could be sent too long, so no upload reaches this refusal by its data alone.
/// </summary>
internal sealed class RefusedCarbUpdates : IAsyncDisposable
{
    private readonly Func<Task<NpgsqlConnection>> _open;
    private readonly string _name = $"refuse_carbs_{Guid.NewGuid():N}";

    private RefusedCarbUpdates(Func<Task<NpgsqlConnection>> open) => _open = open;

    public static async Task<RefusedCarbUpdates> WhereAsync(string condition, Func<Task<NpgsqlConnection>> open)
    {
        var refused = new RefusedCarbUpdates(open);
        await using var conn = await open();
        await conn.ExecuteAsync($"""
            CREATE FUNCTION {refused._name}() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'value too long' USING ERRCODE = '22001'; END $$;
            CREATE TRIGGER {refused._name} BEFORE UPDATE ON carb_intakes FOR EACH ROW
                WHEN ({condition}) EXECUTE FUNCTION {refused._name}();
            """);
        return refused;
    }

    public async ValueTask DisposeAsync()
    {
        await using var conn = await _open();
        await conn.ExecuteAsync($"DROP TRIGGER {_name} ON carb_intakes; DROP FUNCTION {_name}();");
    }
}
