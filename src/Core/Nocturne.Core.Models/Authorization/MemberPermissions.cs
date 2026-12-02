namespace Nocturne.Core.Models.Authorization;

/// <summary>How a membership's roles and direct permissions combine, and what they count as.</summary>
/// <remarks>
/// Every read of a membership's permissions combines them here with the kind of account the
/// membership belongs to, so no reader acts on what a remote account's row stores: only
/// <see cref="CountedFor"/> of it. The writer refuses the rest (<c>MembershipReasons</c>); this is
/// the read side of the same rule, for a row that holds more anyway (a role edited after it was
/// given, or a hand-written row).
/// </remarks>
public static class MemberPermissions
{
    /// <summary>
    /// The union of every role's permissions and the direct permissions, as they count for an
    /// account of <paramref name="kind"/> (<see cref="CountedFor"/>).
    /// </summary>
    public static IEnumerable<string> Effective(
        IEnumerable<IEnumerable<string>> rolePermissions, IEnumerable<string>? directPermissions, SubjectKind kind) =>
        CountedFor(rolePermissions.SelectMany(permissions => permissions).Union(directPermissions ?? []), kind);

    /// <summary>
    /// What <paramref name="permissions"/> count as for an account of <paramref name="kind"/>: all of
    /// them for an account of this server (<see cref="AccountOfThisServer"/>); for any other, only the
    /// permissions that do not run the site (<see cref="Scope.IsDataOnly"/>, the rule a membership is
    /// written by), with full access counted as every data atom.
    /// </summary>
    public static IEnumerable<string> CountedFor(IEnumerable<string> permissions, SubjectKind kind) =>
        AccountOfThisServer.Is(kind)
            ? permissions
            : Scope.NormalizeMemberPermissions(permissions).Where(p => !Scope.AdministrativePermissions.Contains(p));

    /// <summary>
    /// Whether an account not of this server may hold a role of <paramref name="slug"/> holding
    /// <paramref name="permissions"/>: not the owner role, and no permission that runs a site
    /// (<see cref="Scope.IsDataOnly"/>). The writer refuses any other (<c>MembershipReasons</c>).
    /// </summary>
    public static bool IsDataRole(string slug, IEnumerable<string> permissions) =>
        slug != RoleSeeds.Owner && Scope.IsDataOnly(permissions);

    /// <summary>
    /// Whether a role a member's row holds counts as held by an account of <paramref name="kind"/>:
    /// every role for an account of this server, and for any other only one it may hold (<see cref="IsDataRole"/>).
    /// </summary>
    public static bool CountsRole(SubjectKind kind, string slug, IEnumerable<string> permissions) =>
        AccountOfThisServer.Is(kind) || IsDataRole(slug, permissions);
}
