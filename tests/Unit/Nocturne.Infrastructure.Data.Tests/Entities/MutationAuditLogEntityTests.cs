using FluentAssertions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Entities;

public class MutationAuditLogEntityTests
{
    private static readonly Dictionary<string, string> RowPropertyByContextProperty = new()
    {
        [nameof(IAuditContext.SubjectId)] = nameof(MutationAuditLogEntity.ActorSubjectId),
        [nameof(IAuditContext.SubjectName)] = nameof(MutationAuditLogEntity.ActorName),
    };

    /// <summary>
    /// Forensic fields <c>auth_audit_log</c> records for access changes. <c>mutation_audit_log</c> has
    /// no column for them.
    /// </summary>
    private static readonly HashSet<string> RecordedByTheAuthAuditOnly =
    [
        nameof(IAuditContext.UserAgent),
        nameof(IAuditContext.CredentialFingerprint),
    ];

    [Fact]
    public void Create_CopiesEveryActorFieldFromTheAuditContext()
    {
        var context = new TestAuditActor
        {
            SubjectId = Guid.NewGuid(),
            SubjectName = "Alex",
            AuthType = "Bearer",
            IpAddress = "203.0.113.7",
            TokenId = Guid.NewGuid(),
            TraceId = "trace-1",
            Endpoint = "PUT /api/v1/entries",
        };

        var row = MutationAuditLogEntity.Create(
            Guid.NewGuid(), context, "Entry", Guid.NewGuid(), "update", "{}", DateTime.UtcNow);

        var actorProperties = typeof(IAuditContext).GetProperties()
            .Where(p => p.Name is not (nameof(IAuditContext.IsSystem) or nameof(IAuditContext.WriterGrantId)
                or nameof(IAuditContext.IsPlatformAdmin)))
            .Where(p => !RecordedByTheAuthAuditOnly.Contains(p.Name))
            .ToList();
        actorProperties.Should().NotBeEmpty();

        foreach (var property in actorProperties)
        {
            property.GetValue(context).Should().NotBeNull(
                $"set {property.Name} on the stub so the copy is observable");
            var rowPropertyName = RowPropertyByContextProperty.GetValueOrDefault(property.Name, property.Name);
            var onRow = typeof(MutationAuditLogEntity).GetProperty(rowPropertyName);
            onRow.Should().NotBeNull($"the audit row must record {property.Name}");
            onRow!.GetValue(row).Should().Be(
                property.GetValue(context),
                $"{property.Name} must be copied from the audit context");
        }
    }

    [Fact]
    public void Create_RecordsTheCallerInActorSubjectIdAndActorName()
    {
        var caller = Guid.NewGuid();
        var context = new TestAuditActor { SubjectId = caller, SubjectName = "Alex" };

        var row = MutationAuditLogEntity.Create(
            Guid.NewGuid(), context, "Entry", Guid.NewGuid(), "update", "{}", DateTime.UtcNow);

        row.ActorSubjectId.Should().Be(caller);
        row.ActorName.Should().Be("Alex");
    }

    [Fact]
    public void Create_CutsTheTextOfTheRequestToItsColumns()
    {
        var context = new TestAuditActor
        {
            SubjectName = new string('n', 255),
            AuthType = new string('a', 60),
            IpAddress = new string('1', 60),
            TraceId = new string('t', 60),
            Endpoint = "DELETE /api/v1/treatments/" + new string('5', 300),
        };

        var row = MutationAuditLogEntity.Create(
            Guid.NewGuid(), context, "Treatment", Guid.NewGuid(), "delete", null, DateTime.UtcNow);

        row.ActorName.Should().Be(new string('n', 128));
        row.AuthType.Should().HaveLength(50);
        row.IpAddress.Should().HaveLength(45);
        row.TraceId.Should().HaveLength(50);
        row.Endpoint.Should().StartWith("DELETE /api/v1/treatments/555").And.HaveLength(200);
    }

    [Fact]
    public void Create_WithNoAuditContext_LeavesActorFieldsNull()
    {
        var row = MutationAuditLogEntity.Create(
            Guid.NewGuid(), null, "Entry", null, "bulk_delete", null, DateTime.UtcNow);

        row.ActorSubjectId.Should().BeNull();
        row.ActorName.Should().BeNull();
        row.AuthType.Should().BeNull();
        row.IpAddress.Should().BeNull();
        row.TokenId.Should().BeNull();
        row.TraceId.Should().BeNull();
        row.Endpoint.Should().BeNull();
    }
}
