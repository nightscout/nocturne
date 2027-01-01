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
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Models.Connectors;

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
    private Action? _onInvalidated;
    private readonly Mock<ISecretEncryptionService> _encryption = new();
    private readonly TestAuditActor _actor = new();
    private readonly FailingRepository _configurations;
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

        _encryption.Setup(e => e.IsConfigured).Returns(true);
        _encryption
            .Setup(e => e.EncryptSecrets(It.IsAny<Dictionary<string, string>>()))
            .Returns<Dictionary<string, string>>(d => d.ToDictionary(p => p.Key, p => Sealed + p.Value));
        _encryption
            .Setup(e => e.DecryptSecrets(It.IsAny<Dictionary<string, string>>()))
            .Returns<Dictionary<string, string>>(d => d.ToDictionary(p => p.Key, p => p.Value.Replace(Sealed, "")));

        var nudge = new ConnectorPollerNudge();
        nudge.Subscribe(CanonicalName, _nudged.Add);

        _configurations = new FailingRepository(_dbContext.AsFactory());
        _service = new ConnectorConfigurationService(
            _configurations,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            _encryption.Object,
            Mock.Of<ISignalRBroadcastService>(),
            _actor,
            SettableTenantAccessor.Resolved(_tenantId),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [new RecordingInvalidator(_invalidated, () => _onInvalidated?.Invoke()), nudge],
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
            () => Write("unchanged"),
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
        await StandingNoticeAsync();

        await _service.SaveRuntimeSecretsAsync(
            ConnectorName, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["refresh_token"] = "rotated" });
        (await NoticeAsync()).Should().Be("""{"since":5,"answered":false}""");

        await _service.SaveSecretsAsync(ConnectorName, new Dictionary<string, string> { ["password"] = "x" }, modifiedBy: null, saver: null);
        (await NoticeAsync()).Should().Be(AnsweredNotice);
    }

    private const string AnsweredNotice = """{"since":5,"answered":true}""";

    private async Task StandingNoticeAsync()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await _configurations.SetVendorStateAsync(
            CanonicalName, ConnectorVendorStateKeys.SignInNotice, JsonNode.Parse("""{"since":5,"answered":false}""")!, default);
    }

    private async Task<string> NoticeAsync() =>
        (await _configurations.GetVendorStateAsync(CanonicalName, ConnectorVendorStateKeys.SignInNotice, default))!.ToJsonString();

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
    public async Task DeleteConfigurationAsync_InvalidatesForTheTenant()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        _invalidated.Clear();

        (await _service.DeleteConfigurationAsync(ConnectorName)).Should().BeTrue();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
        (await _service.DeleteConfigurationAsync(ConnectorName)).Should().BeFalse();
    }

    private async Task SaveUnchangedAsync(CancellationToken ct)
    {
        var read = await _service.GetStoredAsync(ConnectorName, ct);
        (await _service.SaveConfigurationUnchangedAsync(
                ConnectorName, JsonDocument.Parse("{\"enabled\":true}"), read, modifiedBy: null, carried: null, approvedOrigins: null, ct))
            .Should().NotBeNull();
    }

    private Task Write(string write, CancellationToken ct = default) => write switch
    {
        "save" => _service.SaveConfigurationAsync(ConnectorName, JsonDocument.Parse("{\"enabled\":true}"), ct: ct),
        "unchanged" => SaveUnchangedAsync(ct),
        "both" => _service.SaveConfigurationWithSecretsAsync(
            ConnectorName, JsonDocument.Parse("{}"), new Dictionary<string, string> { ["password"] = "new" }, modifiedBy: null, ct),
        "secrets" => _service.SaveSecretsAsync(
            ConnectorName, new Dictionary<string, string> { ["password"] = "new" }, modifiedBy: null, saver: null, ct),
        "active" => _service.SetActiveAsync(ConnectorName, isActive: true, ct: ct),
        "delete" => _service.DeleteConfigurationAsync(ConnectorName, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(write)),
    };

    [Theory]
    [InlineData("save")]
    [InlineData("unchanged")]
    [InlineData("both")]
    [InlineData("secrets")]
    [InlineData("active")]
    [InlineData("delete")]
    public async Task AWriteThatWasStoredAndStillFailed_InvalidatesForTheTenant(string write)
    {
        await _service.SetActiveAsync(ConnectorName, isActive: false);
        var before = await _configurations.FindAsync(CanonicalName, default);
        _invalidated.Clear();
        _configurations.AfterWrite = () => throw new TransientFault();

        var act = () => Write(write);

        await act.Should().ThrowAsync<TransientFault>();
        (await _configurations.FindAsync(CanonicalName, default)).Should().NotBeEquivalentTo(before, "the write was stored");
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    [Theory]
    [InlineData("save")]
    [InlineData("unchanged")]
    [InlineData("both")]
    [InlineData("secrets")]
    [InlineData("active")]
    public async Task AWriteWhoseSignInHoldCannotBeEnded_InvalidatesForTheTenant(string write)
    {
        await _service.SetActiveAsync(ConnectorName, isActive: false);
        await HoldAsync();
        _invalidated.Clear();
        _configurations.BeforeRemove = () => throw new TransientFault();

        var act = () => Write(write);

        await act.Should().ThrowAsync<TransientFault>();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    /// <summary>The caches tell the poller to run, which must not find the connector still held.</summary>
    [Fact]
    public async Task APersonWhoLeavesOnceTheirWriteIsStored_StillEndsTheSignInHold()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await HoldAsync();
        _invalidated.Clear();
        using var request = new CancellationTokenSource();
        _configurations.AfterWrite = request.Cancel;

        bool? heldWhenTold = null;
        _onInvalidated = () => heldWhenTold = HeldAsync().GetAwaiter().GetResult();

        await Write("secrets", request.Token);

        heldWhenTold.Should().BeFalse();
    }

    [Fact]
    public async Task APersonWhoLeavesOnceTheirWriteIsStored_StillAnswersTheSignInNoticeBeforeTheCachesAreTold()
    {
        await StandingNoticeAsync();
        using var request = new CancellationTokenSource();
        _configurations.AfterWrite = request.Cancel;

        string? noticeWhenTold = null;
        _onInvalidated = () => noticeWhenTold = NoticeAsync().GetAwaiter().GetResult();

        await Write("secrets", request.Token);

        noticeWhenTold.Should().Be(AnsweredNotice);
    }

    [Fact]
    public async Task ANoticeThatCannotBeAnswered_DoesNotFailTheWrite()
    {
        await StandingNoticeAsync();
        await HoldAsync();
        _invalidated.Clear();
        _configurations.AfterSetState = () => throw new TransientFault();

        await Write("secrets");

        (await HeldAsync()).Should().BeFalse();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    /// <summary>The approval of the saved addresses follows the save, so it can fail once the save is stored.</summary>
    [Theory]
    [InlineData("save")]
    [InlineData("unchanged")]
    [InlineData("both")]
    public async Task ASaveWhoseAddressesCannotBeApproved_InvalidatesForTheTenant(string write)
    {
        _actor.IsPlatformAdmin = true;
        await _service.SetActiveAsync(ConnectorName, isActive: false);
        _invalidated.Clear();
        _configurations.AfterSetState = () => throw new TransientFault();

        var act = () => Write(write);

        await act.Should().ThrowAsync<TransientFault>();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    [Fact]
    public async Task APlatformAdminWhoLeavesOnceTheirSaveIsStored_StillApprovesItsAddressesBeforeTheCachesAreTold()
    {
        _actor.IsPlatformAdmin = true;
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        using var request = new CancellationTokenSource();
        _configurations.AfterWrite = request.Cancel;

        bool? approvedWhenTold = null;
        _onInvalidated = () => approvedWhenTold = _configurations
            .GetVendorStateAsync(CanonicalName, ConnectorVendorStateKeys.ApprovedAddresses, default).GetAwaiter().GetResult() is not null;

        await Write("save", request.Token);

        approvedWhenTold.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptingAnotherPerson_InvalidatesForTheTenant(bool answered)
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await _configurations.SetVendorStateAsync(
            CanonicalName,
            FollowedPerson.VendorStateKey,
            JsonSerializer.SerializeToNode(new FollowedPerson(new ListedPerson("p1", "A"), new ListedPerson("p2", "B")))!,
            default);
        _invalidated.Clear();
        _configurations.AfterSetState = answered ? null : () => throw new TransientFault();

        var act = () => _service.AcceptOtherPersonAsync(ConnectorName, "p2");

        if (answered)
            (await act()).Should().BeTrue();
        else
            await act.Should().ThrowAsync<TransientFault>();
        _invalidated.Should().ContainSingle().Which.Should().Be((CanonicalName, _tenantId));
    }

    [Fact]
    public async Task SecretsThatCannotBeEncrypted_InvalidateNothing()
    {
        _encryption.Setup(e => e.IsConfigured).Returns(false);

        var act = () => Write("secrets");

        await act.Should().ThrowAsync<SecretEncryptionNotConfiguredException>();
        _invalidated.Should().BeEmpty();
    }

    /// <summary>A store whose write can fail after it was stored, as one that loses the answer to its commit does.</summary>
    private sealed class FailingRepository(INocturneDbContextFactory contexts)
        : ConnectorConfigurationRepository(contexts, TimeProvider.System)
    {
        public Action? AfterWrite { get; set; }

        public Action? BeforeRemove { get; set; }

        public Action? AfterSetState { get; set; }

        private async Task<T> Stored<T>(Task<T> write)
        {
            var written = await write;
            AfterWrite?.Invoke();
            return written;
        }

        public override Task<ConnectorConfigurationRecord> SaveConfigurationAsync(
            string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy, CancellationToken ct) =>
            Stored(base.SaveConfigurationAsync(connectorName, configurationJson, encryptedAddressesJson, modifiedBy, ct));

        public override Task<ConnectorConfigurationRecord?> SaveConfigurationUnchangedAsync(
            string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy,
            DateTimeOffset? readLastModified, CancellationToken ct) =>
            Stored(base.SaveConfigurationUnchangedAsync(
                connectorName, configurationJson, encryptedAddressesJson, modifiedBy, readLastModified, ct));

        public override Task<ConnectorConfigurationRecord> SaveConfigurationWithSecretsAsync(
            string connectorName, string configurationJson, string? encryptedAddressesJson, string secretsJson, string? modifiedBy, CancellationToken ct) =>
            Stored(base.SaveConfigurationWithSecretsAsync(connectorName, configurationJson, encryptedAddressesJson, secretsJson, modifiedBy, ct));

        public override Task<ConnectorConfigurationRecord> SaveSecretsAsync(
            string connectorName, string secretsJson, string? modifiedBy, CancellationToken ct) =>
            Stored(base.SaveSecretsAsync(connectorName, secretsJson, modifiedBy, ct));

        public override Task<ConnectorConfigurationRecord> SetActiveAsync(
            string connectorName, bool isActive, string? modifiedBy, CancellationToken ct) =>
            Stored(base.SetActiveAsync(connectorName, isActive, modifiedBy, ct));

        public override Task<ConnectorConfigurationRecord?> DeleteAsync(string connectorName, CancellationToken ct) =>
            Stored(base.DeleteAsync(connectorName, ct));

        public override async Task<bool> SetVendorStateAsync(string connectorName, string key, JsonNode value, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var stored = await base.SetVendorStateAsync(connectorName, key, value, ct);
            AfterSetState?.Invoke();
            return stored;
        }

        public override Task<bool> RemoveVendorStateAsync(string connectorName, string key, CancellationToken ct)
        {
            BeforeRemove?.Invoke();
            ct.ThrowIfCancellationRequested();
            return base.RemoveVendorStateAsync(connectorName, key, ct);
        }
    }

    private sealed class RecordingInvalidator(List<(string Connector, Guid Tenant)> sink, Action told) : IConnectorCacheInvalidator
    {
        public void Invalidate(string connectorName, Guid tenantId)
        {
            sink.Add((connectorName, tenantId));
            told();
        }
    }
}
