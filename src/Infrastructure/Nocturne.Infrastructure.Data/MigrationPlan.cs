using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data;

/// <summary>How a pending migration is declared; see <see cref="OverlapSafeAttribute"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationOverlap>))]
public enum MigrationOverlap
{
    [EnumMember(Value = "safe"), JsonStringEnumMemberName("safe")]
    Safe,

    [EnumMember(Value = "unsafe"), JsonStringEnumMemberName("unsafe")]
    Unsafe,

    /// <summary>Carries neither declaration: a migration older than the rule, or the baseline.</summary>
    [EnumMember(Value = "undeclared"), JsonStringEnumMemberName("undeclared")]
    Undeclared,
}

/// <param name="Id">The migration id, as <c>__EFMigrationsHistory</c> records it.</param>
/// <param name="Overlap">How the migration is declared: safe to run while the previous version serves, not safe, or neither.</param>
/// <param name="Reason">The declaration's reason, when it gives one.</param>
public sealed record PendingMigration(string Id, MigrationOverlap Overlap, string? Reason);

/// <summary>
/// The migrations a database lacks, in the order they apply, each with its declaration. Applying
/// them while the previous version serves is safe only when every one is declared safe, and the
/// database holds no migration this build does not know.
/// </summary>
/// <param name="LastApplied">The newest migration the database holds, or null for an empty database.</param>
/// <param name="Pending">Each pending migration with its declaration.</param>
/// <param name="UnknownApplied">The migrations the database holds that are newer than this build: a
/// newer build applied them, so this build's plan, and its <c>migrate</c>, do not apply.</param>
/// <param name="RemovedApplied">The migrations the database holds that this build lacks and that are
/// older than its newest: they left the code after they ran (<see cref="UnknownMigrations.Removed"/>).
/// They do not change the plan.</param>
public sealed record MigrationPlan(
    string? LastApplied,
    IReadOnlyList<PendingMigration> Pending,
    IReadOnlyList<string> UnknownApplied,
    IReadOnlyList<string> RemovedApplied)
{
    /// <summary>True when nothing is pending, too, and false when a newer build migrated the database.</summary>
    public bool OverlapSafe =>
        UnknownApplied.Count == 0 && Pending.All(migration => migration.Overlap == MigrationOverlap.Safe);

    /// <summary>
    /// The plan for <paramref name="pending"/>, read from the declarations on their types in
    /// <paramref name="migrations"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A migration carries both declarations.</exception>
    public static MigrationPlan Of(
        string? lastApplied,
        IEnumerable<string> pending,
        UnknownMigrations unknown,
        IReadOnlyDictionary<string, TypeInfo> migrations) =>
        new(lastApplied, pending.Select(id => Declared(id, migrations[id])).ToList(), unknown.Ahead, unknown.Removed);

    /// <summary>Whether <paramref name="migration"/> is declared safe, and only that.</summary>
    /// <exception cref="InvalidOperationException">It carries both declarations.</exception>
    public static bool IsDeclaredSafe(TypeInfo migration) =>
        Declared(migration.Name, migration).Overlap == MigrationOverlap.Safe;

    private static PendingMigration Declared(string id, TypeInfo type) =>
        (type.GetCustomAttribute<OverlapSafeAttribute>(), type.GetCustomAttribute<NotOverlapSafeAttribute>()) switch
        {
            ({ }, { }) => throw new InvalidOperationException($"{id} is declared both overlap-safe and not."),
            ({ } safe, null) => new(id, MigrationOverlap.Safe, safe.Reason),
            (null, { } notSafe) => new(id, MigrationOverlap.Unsafe, notSafe.Reason),
            _ => new(id, MigrationOverlap.Undeclared, null),
        };
}
