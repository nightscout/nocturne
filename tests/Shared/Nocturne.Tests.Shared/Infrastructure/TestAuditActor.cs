using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// An <see cref="IAuditContext"/> for a test that checks who a write is attributed to. A test that
/// changes the actor mid-run sets its properties.
/// </summary>
public sealed class TestAuditActor : IAuditContext
{
    public Guid? SubjectId { get; set; }
    public string? SubjectName { get; set; }
    public string? AuthType { get; set; }
    public string? IpAddress { get; set; }
    public Guid? TokenId { get; set; }
    public string? CredentialFingerprint { get; set; }
    public bool IsPlatformAdmin { get; set; }
    public string? UserAgent { get; set; }
    public string? TraceId { get; set; }
    public string? Endpoint { get; set; }
    public bool IsSystem { get; set; }
}

public static class TestAuditActorExtensions
{
    /// <summary>
    /// Makes every context the test's factory hands out read <paramref name="actor"/> as the scope's
    /// audit actor, as the request scope does.
    /// </summary>
    public static T ActingAs<T>(this T context, IAuditContext? actor) where T : NocturneDbContext
    {
        context.ReadContext = new TenantReadContext(null, null, actor);
        return context;
    }
}
