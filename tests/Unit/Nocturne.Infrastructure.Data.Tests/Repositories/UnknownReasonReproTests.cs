using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A connector reason a newer build stored still loads on this build: unknown names become
/// <see cref="ConnectorSyncReason.Failed"/>, known names round-trip, and null stays null.
/// </summary>
public class UnknownReasonReproTests : IDisposable
{
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public UnknownReasonReproTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "home");
    }

    public void Dispose() => _db.Dispose();

    private void Seed(string connectorName, ConnectorSyncReason? reason = null)
    {
        using var db = _db.CreateContext(_tenant);
        db.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            ConnectorName = connectorName,
            ConfigurationJson = "{}",
            SecretsJson = "{}",
            LastErrorReason = reason,
        });
        db.SaveChanges();
    }

    [Fact]
    public void AReasonWrittenByANewerBuildStillLoads()
    {
        Seed("dexcom");
        using (var db = _db.CreateContext(_tenant))
            db.Database.ExecuteSqlRaw("UPDATE connector_configurations SET last_error_reason = 'SignInAccountLocked'");

        using (var db = _db.CreateContext(_tenant))
        {
            var row = db.ConnectorConfigurations.AsNoTracking().Single(c => c.ConnectorName == "dexcom");
            row.LastErrorReason.Should().Be(ConnectorSyncReason.Failed);
        }
    }

    [Fact]
    public void AKnownReasonRoundTripsAsItsMemberName()
    {
        Seed("dexcom", ConnectorSyncReason.SignInFailed);

        using (var db = _db.CreateContext(_tenant))
        {
            var stored = db.Database
                .SqlQueryRaw<string>("SELECT last_error_reason AS \"Value\" FROM connector_configurations WHERE connector_name = 'dexcom'")
                .Single();
            stored.Should().Be(nameof(ConnectorSyncReason.SignInFailed));
        }

        using (var db = _db.CreateContext(_tenant))
        {
            var row = db.ConnectorConfigurations.AsNoTracking().Single(c => c.ConnectorName == "dexcom");
            row.LastErrorReason.Should().Be(ConnectorSyncReason.SignInFailed);
        }
    }

    [Fact]
    public void ANullReasonStaysNull()
    {
        Seed("dexcom");

        using var db = _db.CreateContext(_tenant);
        var row = db.ConnectorConfigurations.AsNoTracking().Single(c => c.ConnectorName == "dexcom");
        row.LastErrorReason.Should().BeNull();
    }
}
