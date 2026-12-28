namespace Nocturne.Core.Contracts.Audit;

/// <summary>
/// Provides actor and request metadata for mutation audit logging.
/// Populated per-request by middleware (HTTP) or manually (background services).
/// </summary>
public interface IAuditContext
{
    Guid? SubjectId { get; }
    string? SubjectName { get; }
    string? AuthType { get; }
    string? IpAddress { get; }
    Guid? TokenId { get; }

    /// <summary>
    /// The fingerprint of the credential the caller authenticated with, when it has one: the
    /// audit name of a subjectless credential such as the instance key. Never key material.
    /// </summary>
    string? CredentialFingerprint => null;

    /// <summary>Whether the caller is a platform administrator, the instance key included.</summary>
    bool IsPlatformAdmin => false;

    /// <summary>The request's <c>User-Agent</c>.</summary>
    string? UserAgent => null;

    /// <summary>
    /// Request trace identifier, persisted to the audit logs' <c>correlation_id</c> column.
    /// Distinct from the V4 decomposition correlation on
    /// <c>Nocturne.Infrastructure.Data.Entities.IV4Entity.CorrelationId</c>, which links records
    /// decomposed from one legacy record.
    /// </summary>
    string? TraceId { get; }

    string? Endpoint { get; }

    /// <summary>
    /// True for system/connector/background mutations (no human actor). These are high-volume
    /// automated data ingestion whose provenance is already captured on the records themselves
    /// (e.g. <c>data_source</c>), so they are NOT written to the mutation audit log. Defaults to
    /// false (user-attributed actions), so every existing implementer stays auditable.
    /// </summary>
    bool IsSystem => false;

    /// <summary>
    /// The grant a row inserted in this scope is stamped with as its writer: the actor's own
    /// (<see cref="AuditContextExtensions.GrantId"/>), which an uploader's batch keeps while its
    /// saves are system-attributed to stay out of the mutation audit log.
    /// </summary>
    Guid? WriterGrantId => this.GrantId();
}
