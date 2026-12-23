namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Declares a migration safe to apply while an older version still serves: every version this build
/// upgrades from, not only the one just before, keeps reading and writing correctly on the migrated
/// schema, and the rows it writes afterwards need nothing the migration would have done to them.
/// Adding a nullable column, a column with a constant default, a table with its row level security,
/// or an index built concurrently is safe. Removing, renaming, retyping, tightening or rewriting
/// what an older version reads or writes, or changing a policy of an existing table, is not
/// (<see cref="NotOverlapSafeAttribute"/>).
/// </summary>
/// <remarks>
/// A migration whose <c>Up</c> alters, tightens or writes to existing rows, runs SQL that is not
/// plainly additive or calls a helper gives <see cref="Reason"/>: why an older version is unaffected,
/// in one sentence for the operator who reads it in <c>migration-plan</c>. No reason makes a removal,
/// a dropped unique key or a type change other than a wider <c>varchar</c> safe.
/// <para>
/// Not safe, and easy to miss:
/// <list type="bullet">
/// <item><description>a dropped unique index: an older version's upsert on it fails with 42P10;</description></item>
/// <item><description>a column with a volatile default (<c>gen_random_uuid()</c>): it rewrites the table
/// under a lock;</description></item>
/// <item><description>a required column made nullable, once the new code writes nulls an older version
/// cannot read;</description></item>
/// <item><description>a backfill, a move to another table or a delete: an older version still writes the old shape or
/// the deleted row, and nothing revisits it;</description></item>
/// <item><description>a new meaning for a stored value, which no guard sees.</description></item>
/// </list>
/// </para>
/// <para>
/// To make such a change safe, split it. Add the new shape, and have the code write both and read either.
/// Convert the rows in an <c>IScheduledJob</c> that runs until none are left, so it also reaches rows an
/// older version writes meanwhile. In a later release, drop the old shape with
/// <see cref="NotOverlapSafeAttribute"/>.
/// </para>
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
