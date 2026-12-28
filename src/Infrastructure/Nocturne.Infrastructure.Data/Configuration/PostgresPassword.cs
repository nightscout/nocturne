using System.Data.Common;

namespace Nocturne.Infrastructure.Data.Configuration;

/// <summary>
/// The passwords of the two roles as settings of their own. A deployment that takes a password from a
/// secret store cannot escape it for a connection string, where a <c>;</c> would end the value; given
/// here, it is used as it is, less the newlines at its end, which a secret made from a file has and a
/// connection string cannot keep. The bootstrap Job and the web app's entrypoint drop them too.
/// </summary>
public static class PostgresPassword
{
    public const string AppKey = $"{PostgreSqlConfiguration.SectionName}:AppPassword";

    public const string MigratorKey = $"{PostgreSqlConfiguration.SectionName}:MigratorPassword";

    /// <summary>
    /// <paramref name="connectionString"/> with <paramref name="password"/> in place of any it names;
    /// unchanged when either is empty.
    /// </summary>
    public static string? In(string? connectionString, string? password)
    {
        password = password?.TrimEnd('\n');
        if (string.IsNullOrEmpty(connectionString) || string.IsNullOrEmpty(password))
        {
            return connectionString;
        }

        // Not Npgsql's own builder, which lists every keyword it knows as set by the operator.
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (var synonym in new[] { "PWD", "PSW" })
        {
            builder.Remove(synonym);
        }

        builder["Password"] = password;
        return builder.ConnectionString;
    }
}
