using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>
/// <see cref="TenantUsageReader"/> on PostgreSQL: a connector's error category comes from the stored
/// reason, and the message text is read only for a row with no reason.
/// </summary>
[Trait("Category", "Integration")]
public class TenantUsageReaderPostgresTests(TenantUsageReaderPostgresTests.Database database)
    : IClassFixture<TenantUsageReaderPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("tenant_usage_reader");

    private sealed class Contexts(string connectionString) : SingleReaderDbContextFactory
    {
        public override ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(TestContexts.Context(connectionString));
    }

    private async Task<Guid> SeedTenantAsync(params (string Name, ConnectorSyncReason? Reason, string? Message)[] connectors)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"usage-{tenant:N}", "usage-reader-test");
        }

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        foreach (var (name, reason, message) in connectors)
        {
            db.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                ConnectorName = name,
                ConfigurationJson = "{}",
                IsHealthy = false,
                LastErrorAt = DateTime.UtcNow,
                LastErrorMessage = message,
                LastErrorReason = reason,
            });
        }

        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task<Dictionary<string, string>> CategoriesAsync(Guid tenant)
    {
        var reader = new TenantUsageReader(new Contexts(database.AppConnectionString), TimeProvider.System);
        var usage = (await reader.ReadAsync(tenant, 0, 1, _ => TimeSpan.FromHours(1), CancellationToken.None)).Single();
        return usage.Connectors.ToDictionary(c => c.Type, c => c.ErrorCategory);
    }

    [Fact]
    public async Task ASpecificStoredReasonDecidesTheCategoryOverTheMessageText()
    {
        var tenant = await SeedTenantAsync(("dexcom", ConnectorSyncReason.SignInFailed, "HTTP 503 Service Unavailable"));

        (await CategoriesAsync(tenant))["dexcom"].Should().Be(ConnectorErrorCategory.Auth);
    }

    [Fact]
    public async Task AReasonThatNamesNoCauseIsNotClassifiedFromItsMessage()
    {
        var tenant = await SeedTenantAsync(
            ("dexcom", ConnectorSyncReason.FetchFailed, "HTTP 401 (Unauthorized)"),
            ("glooko", ConnectorSyncReason.Failed, "HTTP 429 Too Many Requests"));

        var categories = await CategoriesAsync(tenant);

        categories["dexcom"].Should().Be(ConnectorErrorCategory.Upstream);
        categories["glooko"].Should().Be(ConnectorErrorCategory.Unknown);
    }

    [Fact]
    public async Task ARowWithNoReasonIsClassifiedFromItsMessage()
    {
        var tenant = await SeedTenantAsync(("dexcom", null, "HTTP 429 Too Many Requests"));

        (await CategoriesAsync(tenant))["dexcom"].Should().Be(ConnectorErrorCategory.RateLimited);
    }

    [Fact]
    public async Task ARowWithNoReasonAndNoMessageIsUnknown()
    {
        var tenant = await SeedTenantAsync(("dexcom", null, null));

        (await CategoriesAsync(tenant))["dexcom"].Should().Be(ConnectorErrorCategory.Unknown);
    }

    [Fact]
    public async Task AReasonNameThisBuildDoesNotDefineIsAStoredReasonAndDoesNotThrow()
    {
        var tenant = await SeedTenantAsync(("dexcom", ConnectorSyncReason.Failed, "HTTP 429 Too Many Requests"));
        await using (var db = TestContexts.Context(database.AppConnectionString, tenant))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE connector_configurations
                SET last_error_reason = 'ReasonANewerBuildWrote', last_error_message = NULL, is_healthy = true
                """);
        }

        (await CategoriesAsync(tenant))["dexcom"].Should().Be(
            ConnectorErrorCategory.Unknown,
            "a stored reason is classified even on a healthy row, which a row with no reason and no message is not (none)");
    }
}
