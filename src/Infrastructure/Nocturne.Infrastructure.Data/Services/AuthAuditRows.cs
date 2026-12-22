using System.Text.Json;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Stages an <c>auth_audit_log</c> row on the context that stages the write it records, so one save
/// commits both and a write that fails leaves no row.
/// </summary>
/// <remarks>
/// The actor is the <see cref="MemberAccessSource"/> when the writer passes one, else the scope's
/// <see cref="IAuditContext"/> named as <see cref="AuthAuditActor.From(IAuditContext)"/> names it, else
/// the system when the scope has no actor or is system-attributed. A scope with no caller at all, and
/// no source, is recorded as <c>anonymous</c>, never as a credential.
/// </remarks>
internal static class AuthAuditRows
{
    internal const string System = "system";
    internal const string Anonymous = "anonymous";
    private const int CredentialLength = 64;

    /// <summary>The <see cref="AuthAuditEventType.SubjectDeleted"/> row, staged on the context that deletes the subject.</summary>
    /// <remarks>
    /// It never holds the request's address or agent: a deletion clears the subject's own from the rows it
    /// keeps, and a person who deletes their account makes this request. A subject deleted with no caller is
    /// their own actor, as <see cref="AuthAuditActor.FromCallerOtherThan"/> has it.
    /// </remarks>
    /// <param name="db">The context that stages the delete.</param>
    /// <param name="subjectId">The subject being deleted.</param>
    /// <param name="actorId">Who the deletion is attributed to; null for the scope's caller.</param>
    /// <param name="reason">Why it was deleted, when a person did not ask for it.</param>
    public static void StageSubjectDeleted(
        NocturneDbContext db, Guid subjectId, Guid? actorId = null, string? reason = null)
    {
        var source = actorId is not null || HasNoCaller(db.AuditContext)
            ? new MemberAccessSource(actorId ?? subjectId)
            : null;
        Stage(
            db, AuthAuditEventType.SubjectDeleted, db.TenantIdOrNull, teamId: null, subjectId,
            reason is null ? null : new Dictionary<string, object?> { ["reason"] = reason },
            source, withClient: false);
    }

    public static void Stage(
        NocturneDbContext db, string eventType, Guid? tenantId, Guid? teamId, Guid? targetSubjectId,
        IReadOnlyDictionary<string, object?>? details, MemberAccessSource? source = null, bool withClient = true)
    {
        var audit = db.AuditContext;
        var actor = ActorOf(audit, source);

        db.AuthAuditLog.Add(new AuthAuditLogEntity
        {
            Id = AuditRowIds.Next(db),
            EventType = eventType,
            TargetSubjectId = targetSubjectId,
            ActorSubjectId = actor.SubjectId,
            ActorCredential = actor.Credential is { } credential ? ColumnText.Fit(credential, CredentialLength) : null,
            TenantId = tenantId,
            TeamId = teamId,
            Success = true,
            IpAddress = withClient ? audit?.IpAddress : null,
            UserAgent = withClient ? audit?.UserAgent : null,
            TraceId = audit?.TraceId,
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details),
        });
    }

    /// <summary>Whether <paramref name="audit"/> is a request that carries no credential, and not the system.</summary>
    public static bool HasNoCaller(IAuditContext? audit) =>
        audit is { IsSystem: false, SubjectId: null, CredentialFingerprint: null, TokenId: null }
        && audit.AuthType is null or nameof(AuthType.None);

    private static AuthAuditActor ActorOf(IAuditContext? audit, MemberAccessSource? source)
    {
        if (source is not null)
            return new AuthAuditActor(source.ActorSubjectId, source.ActorSubjectId is null ? System : null);
        if (audit is null or { IsSystem: true })
            return new AuthAuditActor(null, audit?.AuthType ?? System);
        if (HasNoCaller(audit))
            return new AuthAuditActor(null, Anonymous);
        return AuthAuditActor.From(audit);
    }
}
