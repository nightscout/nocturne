namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Declares a migration safe to apply while an older version still serves: every version this build
/// upgrades from keeps reading and writing correctly on the migrated schema, and the rows it writes
/// afterwards need nothing the migration would have done to them. Adding a nullable column, a column
/// with a constant default, a table with its row level security, or an index built concurrently is
/// safe. Removing, renaming, retyping, tightening or rewriting what an older version reads or writes,
/// or changing a policy of an existing table, is not (<see cref="NotOverlapSafeAttribute"/>).
/// </summary>
/// <remarks>
/// <c>docs/postgres/overlap-safe-migrations.md</c> states the rule. A migration whose <c>Up</c>
/// alters, tightens or writes to existing rows, runs SQL that is not plainly additive or calls a
/// helper gives <see cref="Reason"/>: why an older version is unaffected. No reason makes a removal,
/// a dropped unique key or a type change safe.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OverlapSafeAttribute : Attribute
{
    public OverlapSafeAttribute()
    {
    }

    /// <param name="reason">Why an older version is unaffected by what this migration does.</param>
    public OverlapSafeAttribute(string reason) => Reason = reason;

    public string? Reason { get; }
}

/// <summary>
/// Declares a migration unsafe to apply while an older version still serves, with
/// <see cref="Reason"/>: what that version would break or leave behind. An update that applies it
/// stops the older version first.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NotOverlapSafeAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
