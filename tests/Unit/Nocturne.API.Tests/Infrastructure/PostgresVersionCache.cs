using System.Reflection;
using Nocturne.API.Services.Platform;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The process-wide storage version <see cref="StatusService"/> reads once. A test that needs it cold, or
/// needs it set because its context has no relational connection, swaps it and puts it back.
/// </summary>
internal static class PostgresVersionCache
{
    private static readonly FieldInfo Field = typeof(StatusService).GetField(
        "_postgresVersion", BindingFlags.NonPublic | BindingFlags.Static)!;

    public static string? Current => (string?)Field.GetValue(null);

    /// <summary>Sets the cached version and returns the one it replaced.</summary>
    public static string? Swap(string? version)
    {
        var previous = Current;
        Field.SetValue(null, version);
        return previous;
    }
}
