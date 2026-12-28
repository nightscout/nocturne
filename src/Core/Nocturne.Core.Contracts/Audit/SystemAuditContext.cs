namespace Nocturne.Core.Contracts.Audit;

/// <summary>
/// Audit context for background service mutations (connectors, demo data generator).
/// These services have no HTTP request, so <c>AuditContextMiddleware</c> never runs.
/// Instead, they create a SystemAuditContext and attach it to the DbContext directly.
/// </summary>
public sealed class SystemAuditContext : IAuditContext
{
    /// <summary>The <see cref="AuthType"/> an audit row of a system actor carries.</summary>
    public const string SystemAuthType = "system";

    public Guid? SubjectId => null;
    public string? SubjectName => null;
    public string? AuthType { get; init; }
    public string? IpAddress => null;
    public Guid? TokenId => null;
    public string? TraceId { get; init; }
    public string? Endpoint { get; init; }
    public bool IsSystem => true;

    /// <summary>
    /// Creates a system audit context for a background service endpoint.
    /// </summary>
    /// <param name="endpoint">Descriptive identifier (e.g. "service:demo-generator", "connector:dexcom")</param>
    public static SystemAuditContext ForService(string endpoint) => new()
    {
        AuthType = SystemAuthType,
        Endpoint = endpoint,
        TraceId = Guid.CreateVersion7().ToString()
    };
}
