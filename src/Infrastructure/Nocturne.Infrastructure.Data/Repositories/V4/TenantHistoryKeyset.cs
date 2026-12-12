namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The walk of one tenant's rows of a history-paged table (<see cref="NocturneDbContext.V4HistoryPagedEntities"/>)
/// or a legacy-id table (<see cref="NocturneDbContext.LegacyIdKeyedEntities"/>) by <c>(sys_updated_at, id)</c>, the order <c>ix_&lt;table&gt;_tenant_history</c> holds them in after
/// <c>tenant_id</c>, so each page is read off that index however small the tenant's share of the table.
/// </summary>
/// <remarks>
/// A row a write stamps again moves past the position and is reached once more.
/// </remarks>
internal static class TenantHistoryKeyset
{
    /// <summary>The position before every row.</summary>
    public static readonly DateTime StartAt = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

    public const string Order = "sys_updated_at, id";

    /// <summary>The rows past the position the placeholders <paramref name="at"/> and <paramref name="id"/> name.</summary>
    public static string After(int at, int id) => $"(sys_updated_at, id) > ({{{at}}}, {{{id}}})";

    /// <summary>The rows up to the position the placeholders <paramref name="at"/> and <paramref name="id"/> name, and it.</summary>
    public static string Through(int at, int id) => $"(sys_updated_at, id) <= ({{{at}}}, {{{id}}})";
}
