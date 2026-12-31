using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Every write to a connector's stored configuration must reach the tenant-keyed caches: the auth
/// token caches so the next sync uses the new credentials, and the pollers, which make the tenant's
/// job ledger row due a minute after the write, so a connector the tenant just saved, enabled or
/// removed is read then rather than at the end of its interval or park. Saving secrets and toggling
/// active are writes too, not only the full save.
/// </summary>
public class ConnectorConfigurationInvalidationTests : IDisposable
{
    private const string ConnectorName = "Glooko";

    /// <summary>The name the configuration is stored and invalidated under, whatever the writer passed.</summary>
    private const string CanonicalName = "glooko";

    /// <summary>Marks a secret the encryption service has sealed.</summary>
    private const string Sealed = "sealed:";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly List<(string Connector, Guid Tenant)> _invalidated = [];
    private readonly List<Guid> _nudged = [];
    private readonly ConnectorConfigurationRepository _configurations;
    private readonly ConnectorConfigurationService _service;

    public ConnectorConfigurationInvalidationTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(_tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "tenant",
            DisplayName = "Tenant",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        var encryption = new Mock<ISecretEncryptionService>();
        encryption.Setup(e => e.IsConfigured).Returns(true);
        encryption
            .Setup(e => e.EncryptSecrets(It.IsAny<Dictionary<string, string>>()))
            .Returns<Dictionary<string, string>>(d => d.ToDictionary(p => p.Key, p => Sealed + p.Value));
        encryption
            .Setup(e => e.DecryptSecrets(It.IsAny<Dictionary<string, string>>()))
            .Returns<Dictionary<string, string>>(d => d.ToDictionary(p => p.Key, p => p.Value.Replace(Sealed, "")));

        var nudge = new ConnectorPollerNudge();
        nudge.Subscribe(CanonicalName, _nudged.Add);

        _configurations = new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System);
        _service = new ConnectorConfigurationService(
            _configurations,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            encryption.Object,
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [new RecordingInvalidator(_invalidated), nudge],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SaveConfigurationAsync_InvalidatesForTheTenant()
    {
        await _service.SaveConfigurationAsync(ConnectorName, JsonDocument.Parse("{\"enabled\":true}"));

        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    [Fact]
    public async Task SaveSecretsAsync_InvalidatesForTheTenant()
    {
        await _service.SaveSecretsAsync(ConnectorName, new Dictionary<string, string> { ["password"] = "x" }, modifiedBy: null, saver: null);

        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
        _nudged.Should().ContainSingle().Which.Should().Be(_tenantId);
    }

    [Fact]
    public async Task SaveConfigurationWithSecretsAsync_SealsTheSecretsAndInvalidatesForTheTenant()
    {
        await _service.SaveConfigurationWithSecretsAsync(
            ConnectorName, JsonDocument.Parse("""{"username":"a"}"""),
            new Dictionary<string, string> { ["refresh_token"] = "t" }, "someone");

        var stored = (await _configurations.FindAsync(CanonicalName, default))!;
        stored.SecretsJson.Should().Contain(Sealed + "t");
        stored.ConfigurationJson.Should().Contain("\"username\"").And.NotContain("refresh_token");
        stored.ModifiedBy.Should().Be("someone");
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
        _nudged.Should().ContainSingle().Which.Should().Be(_tenantId);
    }

    [Fact]
    public async Task SaveRuntimeSecretsAsync_StoresTheSecretsAndEmptiesNoCacheNorNudgesThePoller()
    {
        await _configurations.SetActiveAsync(CanonicalName, isActive: true, modifiedBy: null, default);

        await _service.SaveRuntimeSecretsAsync(
            ConnectorName, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" });

        (await _service.GetSecretsAsync(ConnectorName)).Should().Contain("refresh_token", "rotated");
        (await _configurations.FindAsync(CanonicalName, default))!.ModifiedBy
            .Should().Be(IConnectorConfigurationService.RuntimeModifiedBy);
        _invalidated.Should().BeEmpty();
        _nudged.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveRuntimeSecretsAsync_CreatesNothingForAConnectorWithNoConfiguration()
    {
        (await _service.SaveRuntimeSecretsAsync(
            ConnectorName, new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" }))
            .Should().BeFalse();

        (await _configurations.FindAsync(CanonicalName, default)).Should().BeNull();
    }

    [Fact]
    public async Task SaveRuntimeSecretsAsync_KeepsSecretsChangedSinceTheRunReadThem()
    {
        var read = new Dictionary<string, string> { ["password"] = "old" };
        await _service.SaveSecretsAsync(ConnectorName, new() { ["password"] = "new" }, modifiedBy: "owner", saver: null);

        (await _service.SaveRuntimeSecretsAsync(
            ConnectorName, read, new Dictionary<string, string>(read) { ["refresh_token"] = "rotated" }))
            .Should().BeFalse();

        (await _service.GetSecretsAsync(ConnectorName)).Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "new" });
        (await _configurations.FindAsync(CanonicalName, default))!.ModifiedBy.Should().Be("owner");
    }

    [Fact]
    public async Task SaveRuntimeSecretsAsync_OfSecretsTheConnectorAlreadyHolds_WritesNothingAndSaysItHoldsThem()
    {
        var held = new Dictionary<string, string> { ["refresh_token"] = "rotated" };
        await _service.SaveSecretsAsync(ConnectorName, held, modifiedBy: "owner", saver: null);

        (await _service.SaveRuntimeSecretsAsync(ConnectorName, new Dictionary<string, string>(), held)).Should().BeTrue();

        (await _configurations.FindAsync(CanonicalName, default))!.ModifiedBy.Should().Be("owner");
    }

    [Fact]
    public async Task APersonsWrite_EndsTheSignInHold_AndKeepsTheOtherState()
    {
        Func<Task>[] writes =
        [
            () => _service.SaveConfigurationAsync(ConnectorName, JsonDocument.Parse("{\"enabled\":true}")),
            () => _service.SaveSecretsAsync(ConnectorName, new Dictionary<string, string> { ["password"] = "x" }, modifiedBy: null, saver: null),
            () => _service.SaveConfigurationWithSecretsAsync(
                ConnectorName, JsonDocument.Parse("{}"), new Dictionary<string, string> { ["password"] = "x" }, modifiedBy: null),
            () => _service.SetActiveAsync(ConnectorName, isActive: true),
        ];
        await writes[0]();

        foreach (var write in writes)
        {
            await HoldAsync();

            await write();

            (await HeldAsync()).Should().BeFalse();
            (await _configurations.GetVendorStateAsync(CanonicalName, "cursor", default))!.GetValue<int>().Should().Be(7);
        }
    }

    [Fact]
    public async Task OnlyAPersonsWrite_AnswersTheSignInNotice()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await _configurations.SetVendorStateAsync(
            CanonicalName, ConnectorVendorStateKeys.SignInNotice, JsonNode.Parse("""{"since":5,"answered":false}""")!, default);

        await _service.SaveRuntimeSecretsAsync(
            ConnectorName, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" });
        (await NoticeAsync()).Should().Be("""{"since":5,"answered":false}""");

        await _service.SaveSecretsAsync(ConnectorName, new Dictionary<string, string> { ["password"] = "x" }, modifiedBy: null, saver: null);
        (await NoticeAsync()).Should().Be("""{"since":5,"answered":true}""");

        async Task<string> NoticeAsync() =>
            (await _configurations.GetVendorStateAsync(CanonicalName, ConnectorVendorStateKeys.SignInNotice, default))!.ToJsonString();
    }

    [Fact]
    public async Task SaveRuntimeSecretsAsync_LeavesTheSignInHold()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await HoldAsync();

        await _service.SaveRuntimeSecretsAsync(
            ConnectorName, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" });

        (await HeldAsync()).Should().BeTrue();
    }

    private async Task HoldAsync()
    {
        await _configurations.SetVendorStateAsync(CanonicalName, "cursor", JsonValue.Create(7), default);
        await _configurations.SetVendorStateAsync(CanonicalName, ConnectorVendorStateKeys.SignInHold, new JsonObject(), default);
    }

    private async Task<bool> HeldAsync() =>
        await _configurations.GetVendorStateAsync(CanonicalName, ConnectorVendorStateKeys.SignInHold, default) is not null;

    [Fact]
    public async Task SaveRuntimeSecretsAsync_LeavesADeletedConnectorDeleted()
    {
        await _service.SaveConfigurationAsync(ConnectorName, JsonDocument.Parse("{\"enabled\":true}"));
        await _service.DeleteConfigurationAsync(ConnectorName);

        var stored = await _service.SaveRuntimeSecretsAsync(
            ConnectorName, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" });

        stored.Should().BeFalse();
        (await _configurations.FindAsync(CanonicalName, default)).Should().BeNull();
    }

    [Fact]
    public async Task SetActiveAsync_InvalidatesForTheTenant()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);

        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    [Fact]
    public async Task DeleteConfigurationAsync_InvalidatesOnlyWhenARowWasDeleted()
    {
        (await _service.DeleteConfigurationAsync(ConnectorName)).Should().BeFalse();
        _invalidated.Should().BeEmpty();

        await _service.SetActiveAsync(ConnectorName, isActive: true);
        _invalidated.Clear();

        (await _service.DeleteConfigurationAsync(ConnectorName)).Should().BeTrue();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    private sealed class RecordingInvalidator(List<(string Connector, Guid Tenant)> sink) : IConnectorCacheInvalidator
    {
        public void Invalidate(string connectorName, Guid tenantId) => sink.Add((connectorName, tenantId));
    }
}
