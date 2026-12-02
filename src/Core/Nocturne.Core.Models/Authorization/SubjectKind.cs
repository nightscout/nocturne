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
/// a manager or an administrator (<see cref="SubjectStanding"/>), and any permission that runs a
/// site (<see cref="MemberScopeResolver.CountedPermissions"/>).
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
/// Whether an account is an active account of a person who signs in on this server: the loaded form
/// of the standing rule <c>OrphanedSubjectFilter</c> applies in SQL.
/// </summary>
public static class SubjectStanding
{
    public static bool Holds(bool isActive, bool isSystemSubject, bool isDemoSubject, SubjectKind kind) =>
        isActive && !isSystemSubject && !isDemoSubject && kind == SubjectKind.Local;
}
