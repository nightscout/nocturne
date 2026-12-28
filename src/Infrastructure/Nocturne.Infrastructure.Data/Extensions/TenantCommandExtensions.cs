using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Extensions;

internal static class TenantCommandExtensions
{
    /// <summary>
    /// Plain ADO.NET on the context's connection and transaction, which carry its tenant: EF's raw SQL would read the
    /// braces of a JSON path as format placeholders.
    /// </summary>
    public static NpgsqlCommand TenantCommand(this NocturneDbContext db, string sql) =>
        new(sql, (NpgsqlConnection)db.Database.GetDbConnection())
        {
            Transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction(),
        };
}
