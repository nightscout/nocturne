using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The tenant and soft-delete predicates the query filters add to a LINQ read, for raw SQL to take
/// from one place. A query names <c>LIVE_ROWS(alias)</c> where those predicates go, and the call
/// names the aliases it expects, so a query that forgets its token, or names one it was not given,
/// throws instead of reading deleted rows with no partial-index plan.
/// </summary>
/// <remarks>
/// The tenant is always sent as a parameter. A statement that must see deleted rows (a restore, a
/// purge) or that reads across tenants does not use this.
/// </remarks>
public static partial class LiveRows
{
    [GeneratedRegex(@"LIVE_ROWS(?:\((?<alias>[A-Za-z_][A-Za-z0-9_]*)\))?", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    /// <summary>
    /// <paramref name="query"/> with each <c>LIVE_ROWS(alias)</c> replaced, the tenant appended to its
    /// arguments once and shared by every token.
    /// </summary>
    /// <exception cref="ArgumentException">A token and the aliases disagree, as in <see cref="Expand"/>.</exception>
    public static FormattableString Apply(Guid tenantId, FormattableString query, params string[] aliases) =>
        FormattableStringFactory.Create(
            Expand(query.Format, $"{{{query.ArgumentCount}}}", aliases),
            [.. query.GetArguments(), tenantId]);

    /// <summary>
    /// <paramref name="sql"/> with each <c>LIVE_ROWS(alias)</c> replaced by <paramref name="tenantPlaceholder"/>
    /// compared to <c>alias.tenant_id</c> and <c>alias.deleted_at IS NULL</c>, for a statement whose
    /// tenant parameter the caller sends itself (<c>@tenant</c>, <c>$1</c>, <c>{0}</c>).
    /// </summary>
    /// <exception cref="ArgumentException">
    /// No alias is given, a given alias has no token in <paramref name="sql"/>, or <paramref name="sql"/>
    /// names a token for an alias that was not given.
    /// </exception>
    public static string Expand(string sql, string tenantPlaceholder, params string[] aliases)
    {
        if (aliases.Length == 0)
            throw new ArgumentException("No alias is named.", nameof(aliases));

        var named = aliases.ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var expanded = Token().Replace(sql, match =>
        {
            var alias = match.Groups["alias"].Value;
            if (!named.Contains(alias))
                throw new ArgumentException($"The query names {match.Value}, which is not one of {string.Join(", ", aliases)}.", nameof(sql));

            found.Add(alias);
            return $"{alias}.tenant_id = {tenantPlaceholder} AND {alias}.deleted_at IS NULL";
        });

        if (named.Except(found).FirstOrDefault() is { } missing)
            throw new ArgumentException($"The query names no LIVE_ROWS({missing}).", nameof(sql));

        return expanded;
    }
}
