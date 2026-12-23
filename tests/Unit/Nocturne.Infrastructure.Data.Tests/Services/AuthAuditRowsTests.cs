using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class AuthAuditRowsTests : IDisposable
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test");

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void An_actor_credential_cut_to_the_column_never_ends_on_half_a_surrogate_pair()
    {
        using var context = _db.CreateContext().ActingAs(new TestAuditActor
        {
            AuthType = "T",
            CredentialFingerprint = new string('f', 61) + "\U0001F600tail",
        });

        AuthAuditRows.Stage(context, "test", TenantId, null, null, new Dictionary<string, object?>());

        context.ChangeTracker.Entries<AuthAuditLogEntity>().Should().ContainSingle()
            .Which.Entity.ActorCredential.Should().Be("T:" + new string('f', 61));
    }
}
