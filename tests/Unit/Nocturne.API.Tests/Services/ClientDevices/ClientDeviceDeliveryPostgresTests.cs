using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.ClientDevices;
using Nocturne.API.Tests.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.ClientDevices;

/// <summary>
/// A device that takes an alert from its snapshot settles that alert's delivery, and a delivery another
/// session holds does not keep the alert from it. On PostgreSQL, since the second is about its locks.
/// </summary>
[Trait("Category", "Integration")]
public class ClientDeviceDeliveryPostgresTests(ClientDeviceDeliveryPostgresTests.Database database)
    : IClassFixture<ClientDeviceDeliveryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("client_device_delivery");

    [Theory]
    [InlineData(false, "delivered")]
    [InlineData(true, "failed")]
    public async Task A_snapshot_gives_the_alert_and_settles_its_delivery_unless_another_session_holds_it(
        bool held, string status)
    {
        var (tenant, owner, device, delivery) = await SeedAsync();
        await using var other = await database.OpenMigratorConnectionAsync();
        await using var hold = await other.BeginTransactionAsync();
        if (held)
            await HoldAsync(other, tenant, delivery);

        var intents = await Service(tenant).GetActiveIntentsAsync(device, owner).WaitAsync(TimeSpan.FromSeconds(20));

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
        await hold.RollbackAsync();
        await using var db = Context(tenant);
        (await db.AlertDeliveries.AsNoTracking().SingleAsync(d => d.Id == delivery)).Status.Should().Be(status);
    }

    private static async Task HoldAsync(NpgsqlConnection connection, Guid tenant, Guid delivery)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT set_config('app.current_tenant_id', '{tenant}', true);
            SELECT 1 FROM alert_deliveries WHERE id = '{delivery}' FOR UPDATE;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.NextResultAsync();
        (await reader.ReadAsync()).Should().BeTrue("the row has to be held");
    }

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private ClientDeviceService Service(Guid tenant)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        return new ClientDeviceService(
            contexts,
            new OAuthGrantRepository(contexts),
            Mock.Of<IOAuthGrantService>(),
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            TestRelayGate.Off,
            DeliveryServices.Build(contexts, SettableTenantAccessor.Resolved(tenant), new ServiceCollection().BuildServiceProvider()),
            TimeProvider.System,
            NullLogger<ClientDeviceService>.Instance);
    }

    private async Task<(Guid Tenant, Guid Owner, Guid Device, Guid Delivery)> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var connection = await database.OpenMigratorConnectionAsync())
            await connection.SeedTenantAsync(tenant, $"device-{tenant:N}", "client-device-delivery-test");

        var (owner, device, delivery) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (rule, excursion, instance) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var now = DateTime.UtcNow;
        await using var db = Context(tenant);
        db.Subjects.Add(new SubjectEntity { Id = owner, Name = "Owner" });
        db.ClientDevices.Add(new ClientDeviceEntity
        {
            Id = device, TenantId = tenant, SubjectId = owner, InstallId = "c1", Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        });
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule, TenantId = tenant, Name = "Low", ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""", Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low, IsEnabled = true, CreatedAt = now.AddHours(-1), UpdatedAt = now.AddHours(-1),
            Channels =
            [
                new AlertRuleChannelEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, ChannelType = ChannelType.DeviceAction,
                    Destination = DeviceKinds.Companion, Metadata = """{"capabilities":["notify"]}""",
                },
            ],
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion, TenantId = tenant, AlertRuleId = rule, StartedAt = now.AddMinutes(-1),
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instance, TenantId = tenant, AlertExcursionId = excursion, Status = "triggered", TriggeredAt = now.AddMinutes(-1),
        });
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = delivery, TenantId = tenant, AlertInstanceId = instance, ChannelType = ChannelType.DeviceAction,
            Destination = DeviceKinds.Companion, Status = "failed", LastError = DeviceActionProvider.NotConnected, CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return (tenant, owner, device, delivery);
    }
}
