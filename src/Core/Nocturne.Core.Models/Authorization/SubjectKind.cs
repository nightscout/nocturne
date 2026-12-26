namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Which server an account belongs to. Stored on the subject's row and never changed after the row
/// is written, so every reader of a subject holds it.
/// </summary>
/// <remarks>
/// A remote account is a person whose account is on another Nocturne server: a name and a home
/// server, held here so a membership has someone to belong to. It holds no credential on this
/// server and is no account holder here, so everything this server offers an account holder reads
/// this kind first: a way to sign in, recovery, a credential minted for them, standing as an owner,
/// a manager or an administrator (<see cref="SubjectStanding"/>, <see cref="TenantOwnership"/>), and
/// any permission that runs a site (<see cref="MemberPermissions.CountedFor"/>). Whether an account is
/// one of this server's is <see cref="AccountOfThisServer.Is"/>, and nothing else.
/// <para>
/// The system and demo subjects are local accounts told apart by their own columns, which this
/// kind can take over.
/// </para>
/// </remarks>
public enum SubjectKind
{
    /// <summary>An account of this server.</summary>
    Local,

    /// <summary>An account of another server, known here by its home server and its id there.</summary>
    Remote,
}

/// <summary>
/// A membership write would have given a remote account (<see cref="SubjectKind.Remote"/>) the owner
/// role or a permission that runs a site (<see cref="Scope.AdministrativePermissions"/>).
/// </summary>
public sealed class RemoteAccountAccessException(Guid subjectId) : InvalidOperationException(Detail)
{
    /// <summary>The refusal a caller reads.</summary>
    public const string Detail =
        "A person whose account is on another server cannot be an owner or hold a permission that runs the site.";

    public Guid SubjectId { get; } = subjectId;
}

/// <summary>
/// A membership write would have made an owner of a subject whose only way in is Nocturne Relay
/// (<see cref="RelayPasskeyStanding.SignsInOnlyThroughRelay"/>), which stops when the relay's plan ends.
/// </summary>
public sealed class RelayOnlyOwnerException(Guid subjectId) : InvalidOperationException(Detail)
{
    /// <summary>The refusal a caller reads.</summary>
    public const string Detail =
        "This person signs in only through Nocturne Relay. They add a passkey before they can own a site.";

    /// <summary>The <c>error</c> code of the refusal, which the web reads.</summary>
    public const string Code = "relay_only_owner";

    public Guid SubjectId { get; } = subjectId;
}

/// <summary>
/// A membership write would have given the owner role to a member whose access is paused: an owner cannot be paused,
/// so somebody resumes the member first.
/// </summary>
public sealed class PausedOwnerException(Guid subjectId) : InvalidOperationException(Detail)
{
    /// <summary>The refusal a caller reads.</summary>
    public const string Detail = "This person's access is paused. Resume it before they become an owner.";

    /// <summary>The <c>error</c> code of the refusal, which the web reads.</summary>
    public const string Code = "member_paused";

    public Guid SubjectId { get; } = subjectId;
}

/// <summary>
/// Whether an account is an active account of a person who signs in on this server: the loaded form
/// of the standing rule <c>OrphanedSubjectFilter</c> applies in SQL.
/// </summary>
public static class SubjectStanding
{
    public static bool Holds(bool isActive, bool isSystemSubject, bool isDemoSubject, SubjectKind kind) =>
        isActive && !isSystemSubject && !isDemoSubject && AccountOfThisServer.Is(kind);
}

/// <summary>
/// Whether an account is one of this server's: the one rule, read of a loaded row and, mapped to
/// SQL by <c>LocalAccountFilter</c>, inside a query. An account whose row was not found is read as
/// another server's.
/// </summary>
public static class AccountOfThisServer
{
    public static bool Is(SubjectKind kind) => kind == SubjectKind.Local;
}

/// <summary>
/// Whether a membership owns its tenant: it holds the owner role, and its account is one of this
/// server's (<see cref="AccountOfThisServer"/>), so a row that gives a remote account the owner role is
/// not read as an owner. The loaded form of the rule <c>TenantOwnerFilter.Owns</c> applies in SQL.
/// </summary>
public static class TenantOwnership
{
    public static bool Holds(SubjectKind kind, IEnumerable<string> roleSlugs) =>
        HoldsAnyOf(kind, roleSlugs, RoleSeeds.Owner);

    /// <summary>
    /// Whether a member whose account is of <paramref name="kind"/> holds one of
    /// <paramref name="seedRoles"/>, seed roles that run the site and so count only for an account of
    /// this server, as the owner role does.
    /// </summary>
    public static bool HoldsAnyOf(SubjectKind kind, IEnumerable<string> roleSlugs, params string[] seedRoles) =>
        AccountOfThisServer.Is(kind) && roleSlugs.Any(seedRoles.Contains);
}
