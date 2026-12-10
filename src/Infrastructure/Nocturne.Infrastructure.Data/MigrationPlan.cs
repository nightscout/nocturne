using System.Reflection;
using System.Text.Json.Serialization;

namespace Nocturne.Infrastructure.Data;

/// <summary>How a pending migration is declared; see <see cref="OverlapSafeAttribute"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationOverlap>))]
public enum MigrationOverlap
{
    [JsonStringEnumMemberName("safe")]
    Safe,

    [JsonStringEnumMemberName("unsafe")]
    Unsafe,

    /// <summary>Carries neither declaration: a migration older than the rule, or the baseline.</summary>
    [JsonStringEnumMemberName("undeclared")]
    Undeclared,
}

/// <param name="Id">The migration id, as <c>__EFMigrationsHistory</c> records it.</param>
/// <param name="Reason">The declaration's reason, when it gives one.</param>
public sealed record PendingMigration(string Id, MigrationOverlap Overlap, string? Reason);

/// <summary>
/// The migrations a database lacks, in the order they apply, each with its declaration. Applying
/// them while the previous version serves is safe only when every one is declared safe.
/// </summary>
/// <param name="LastApplied">The newest migration the database holds, or null for an empty database.</param>
public sealed record MigrationPlan(string? LastApplied, IReadOnlyList<PendingMigration> Pending)
{
    /// <summary>True when nothing is pending, too.</summary>
    public bool OverlapSafe => Pending.All(migration => migration.Overlap == MigrationOverlap.Safe);

    /// <summary>
    /// The plan for <paramref name="pending"/>, read from the declarations on their types in
    /// <paramref name="migrations"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A migration carries both declarations.</exception>
    public static MigrationPlan Of(
        string? lastApplied, IEnumerable<string> pending, IReadOnlyDictionary<string, TypeInfo> migrations) =>
        new(lastApplied, pending.Select(id => Declared(id, migrations[id])).ToList());

    private static PendingMigration Declared(string id, TypeInfo type) =>
        (type.GetCustomAttribute<OverlapSafeAttribute>(), type.GetCustomAttribute<NotOverlapSafeAttribute>()) switch
        {
            ({ }, { }) => throw new InvalidOperationException($"{id} is declared both overlap-safe and not."),
            ({ } safe, null) => new(id, MigrationOverlap.Safe, safe.Reason),
            (null, { } notSafe) => new(id, MigrationOverlap.Unsafe, notSafe.Reason),
            _ => new(id, MigrationOverlap.Undeclared, null),
        };
}
