using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The secrets a run writes back, on PostgreSQL under the runtime role with the real encryption, whose
/// ciphertext differs each time: the run reads them as a scheduled sync does, and its write lands only
/// while the store holds what it read.
/// </summary>
[Trait("Category", "Integration")]
public class RuntimeSecretsPostgresTests(RuntimeSecretsPostgresTests.Database database)
    : IClassFixture<RuntimeSecretsPostgresTests.Database>
{
    private const string Connector = "carelink";

    public sealed class Database() : MigratedDatabase("runtime_secrets");

    [Fact]
    public async Task APasswordSavedAfterTheRunReadItsSecretsStays_AndTheTokenOfTheRunIsNotStored()
    {
        var service = await SeedAsync(new() { ["password"] = "old" });
        var run = await ReadAsync(service);
        await service.SaveSecretsAsync(Connector, new() { ["password"] = "new" }, modifiedBy: "owner", saver: null);

        (await RotateAsync(service, run, "rotated")).Should().BeFalse();

        (await service.GetSecretsAsync(Connector)).Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "new" });
        run.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task APasswordSavedBetweenTheCompareAndTheWriteStays()
    {
        SavingAfterARead? configurations = null;
        var service = await SeedAsync(new() { ["password"] = "old" }, contexts => configurations = new(contexts));
        var run = await ReadAsync(service);
        configurations!.AfterNextRead = () =>
            service.SaveSecretsAsync(Connector, new() { ["password"] = "new" }, modifiedBy: "owner", saver: null);

        (await RotateAsync(service, run, "rotated")).Should().BeFalse();

        (await service.GetSecretsAsync(Connector)).Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "new" });
        run.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task ARunWritesOverItsOwnFirstWrite()
    {
        var service = await SeedAsync(new() { ["password"] = "old" });
        var run = await ReadAsync(service);

        (await RotateAsync(service, run, "first")).Should().BeTrue();
        (await RotateAsync(service, run, "second")).Should().BeTrue();

        (await service.GetSecretsAsync(Connector)).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["password"] = "old", ["refreshToken"] = "second" });
    }

    [Fact]
    public async Task AConnectorDeletedDuringTheRunIsNotCreatedAgain()
    {
        var service = await SeedAsync(new() { ["password"] = "old" });
        var run = await ReadAsync(service);
        await service.DeleteConfigurationAsync(Connector);

        (await RotateAsync(service, run, "rotated")).Should().BeFalse();

        (await service.GetConfigurationAsync(Connector)).Should().BeNull();
    }

    private static Task<bool> RotateAsync(
        ConnectorConfigurationService service, CareLinkConnectorConfiguration run, string token) =>
        service.MergeSecretsAsync(
            run, new Dictionary<string, string?> { ["refreshToken"] = token }, NullLogger.Instance);

    private static Task<CareLinkConnectorConfiguration> ReadAsync(ConnectorConfigurationService service) =>
        new ConnectorConfigurationLoader<CareLinkConnectorConfiguration>(
                new ConnectorRegistration<CareLinkConnectorConfiguration>(new(), "CareLink"),
                service,
                NullLogger<ConnectorConfigurationLoader<CareLinkConnectorConfiguration>>.Instance,
                TimeProvider.System)
            .LoadForTenantAsync(CancellationToken.None);

    private sealed class SavingAfterARead(INocturneDbContextFactory contexts)
        : ConnectorConfigurationRepository(contexts, TimeProvider.System)
    {
        public Func<Task>? AfterNextRead { get; set; }

        public override async Task<ConnectorConfigurationRecord?> FindAsync(string connectorName, CancellationToken ct)
        {
            var read = await base.FindAsync(connectorName, ct);
            if (AfterNextRead is { } save)
            {
                AfterNextRead = null;
                await save();
            }

            return read;
        }
    }

    private async Task<ConnectorConfigurationService> SeedAsync(
        Dictionary<string, string> secrets, Func<INocturneDbContextFactory, ConnectorConfigurationRepository>? repository = null)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"runtime-{tenant:N}", "runtime-secrets-test");
        }

        var contexts = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant));
        var service = new ConnectorConfigurationService(
            repository?.Invoke(contexts) ?? new ConnectorConfigurationRepository(contexts, TimeProvider.System),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(contexts),
            new SecretEncryptionService(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { [ServiceNames.ConfigKeys.InstanceKey] = "runtime-secrets-test-key" })
                    .Build(),
                NullLogger<SecretEncryptionService>.Instance),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            SettableTenantAccessor.Resolved(tenant),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);

        using var configuration = JsonDocument.Parse("""{"enabled":true,"username":"someone@example.com"}""");
        await service.SaveConfigurationAsync(Connector, configuration);
        await service.SaveSecretsAsync(Connector, secrets, modifiedBy: "owner", saver: null);
        return service;
    }
}
