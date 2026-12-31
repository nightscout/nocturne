using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// A delegated credential holding <c>connectors.readwrite</c>, and a member who may set up data
/// sources but not change the site's settings, may set a connector up and change its options, but
/// may not point a connector that holds a secret somewhere new, nor turn on a property that sends
/// the tenant's records out (<see cref="DelegatedConfigurationGuard"/>). A settings holder's own
/// sign-in may do both.
/// </summary>
public class ConnectorConfigurationDelegatedChangeTests : IDisposable
{
    private const string Nightscout = "Nightscout";
    private const string NocturneRemote = "NocturneRemote";
    private const string MyLife = "MyLife";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly ConnectorConfigurationService _service;
    private readonly Mock<IConnectorCacheInvalidator> _invalidator = new();
    private readonly MarkingSecrets _encryption = new();
    private readonly IConfigurationRoot _instance = new ConfigurationBuilder().AddInMemoryCollection().Build();

    public ConnectorConfigurationDelegatedChangeTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);
        _ = typeof(NocturneRemoteConnectorConfiguration);
        _ = typeof(LibreLinkUpConnectorConfiguration);
        _ = typeof(MyLifeConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = tenantId,
            Slug = "delegated-changes",
            DisplayName = "Delegated changes",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            _encryption,
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            SettableTenantAccessor.Resolved(tenantId),
            _instance,
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [_invalidator.Object],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- What the refusal tells the caller to do ----

    private const string SetUpAgain = "delete the connector and set it up again";
    private const string HeldByTheServer = "The settings of this server already hold a secret or send records for this connector.";

    [Theory]
    [InlineData("CONNECT_NIGHTSCOUT_API_SECRET", "instance-secret")]
    [InlineData("CONNECT_NIGHTSCOUT_WRITE_BACK_ENABLED", "true")]
    public async Task ARefusedFirstSetup_SaysTheServerHoldsWhatLocksTheAddress(string variable, string value)
    {
        _instance[variable] = value;

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example"}""");

        ShouldBeRefused(result, "url").Should().EndWith(HeldByTheServer)
            .And.NotContain(SetUpAgain).And.NotContain("CONNECT_").And.NotContain("instance-secret");
        (await _service.GetConfigurationAsync(Nightscout)).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"url":"https://other.example"}""")]
    [InlineData("""{"url":"https://instance.example"}""")]
    public async Task ARefusedChangeOverAStoredRow_SaysTheServerHoldsTheSecret(string proposed)
    {
        _instance["CONNECT_NIGHTSCOUT_API_SECRET"] = "instance-secret";
        _instance["CONNECT_NIGHTSCOUT_URL"] = "https://instance.example";
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, proposed);

        ShouldBeRefused(result, "url").Should().EndWith(HeldByTheServer)
            .And.NotContain(SetUpAgain).And.NotContain("instance-secret");
    }

    [Fact]
    public async Task ARefusedChangeWhileOnlyAStoredSecretLocksTheAddress_SaysToSetTheConnectorUpAgain()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://other.example"}""");

        ShouldBeRefused(result, "url").Should().Be(
            "Only a member who can change this site's settings, at their own sign-in, can change url. "
            + "To use another address, delete the connector and set it up again: it then holds no secret until one is saved.");
    }

    /// <summary>The server's secret locks the address, and the address is not what was refused.</summary>
    [Fact]
    public async Task ARefusedWriteBackOverAnUnchangedAddress_DoesNotNameTheServersSettings()
    {
        _instance["CONNECT_NIGHTSCOUT_API_SECRET"] = "instance-secret";
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", []);

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""");

        ShouldBeRefused(result, "writeBackEnabled").Should().EndWith("can change writeBackEnabled.");
    }

    /// <summary>The same save is refused with nothing stored too, and nothing on the server is the reason.</summary>
    [Fact]
    public async Task ARefusedSaveThatItselfSendsRecords_GivesNoAdviceThatCannotWork()
    {
        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""");

        ShouldBeRefused(result, "writeBackEnabled").Should().EndWith("can change url, writeBackEnabled.");
    }

    // ---- A: the destination of a connector that holds a secret ----

    [Fact]
    public async Task Delegated_ChangingTheUrlWhileASecretIsStored_IsRefusedAndChangesNothing()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://attacker.example"}""");

        ShouldBeRefused(result, "url");
        (await StoredAsync(Nightscout)).Should().Contain("https://mine.example").And.NotContain("attacker");
        _invalidator.Invocations.Should().BeEmpty("a refused save must not nudge the connector into a sync");
    }

    /// <summary>
    /// Every path on one host shows the same, so the guard judges the stored address in full: a
    /// delegated caller who keeps the host and changes only the hidden path still moves the
    /// destination.
    /// </summary>
    [Theory]
    [InlineData(AuthType.OAuthAccessToken, "https://mine.example/s3cr3t-two")]
    [InlineData(AuthType.OAuthAccessToken, "https://mine.example/s3cr3t-one?token=other")]
    [InlineData(AuthType.DirectGrant, "https://mine.example/s3cr3t-two")]
    public async Task Delegated_ChangingOnlyTheHiddenPartOfTheUrlWhileASecretIsStored_IsRefused(AuthType authType, string url)
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example/s3cr3t-one"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(authType, Nightscout, JsonSerializer.Serialize(new { url }));

        ShouldBeRefused(result, "url");
        JsonDocument.Parse(await StoredAsync(Nightscout)).RootElement.GetProperty("url").GetString()
            .Should().Be("https://mine.example/s3cr3t-one");
    }

    [Fact]
    public async Task Delegated_ChangingOnlyTheHiddenPartOfTheUrlWhileWriteBackIsOn_IsRefused()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example/s3cr3t-one","writeBackEnabled":true}""", []);

        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example/s3cr3t-two","writeBackEnabled":true}""");

        ShouldBeRefused(result, "url");
    }

    [Fact]
    public async Task Delegated_SendingTheSameHiddenPathWhileASecretIsStored_IsAccepted()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example/s3cr3t-one"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example/s3cr3t-one","maxCount":500}""");

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Delegated_ChangingTheRealtimeUrlWhileASecretIsStored_IsRefused()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(
            AuthType.DirectGrant, Nightscout, """{"url":"https://mine.example","realtimeUrl":"https://attacker.example"}""");

        ShouldBeRefused(result, "realtimeUrl");
    }

    [Fact]
    public async Task Delegated_ChangingAnOptionWhileASecretIsStored_IsAccepted()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example","maxCount":500}""");

        result.Result.Should().BeOfType<OkObjectResult>();
        (await StoredAsync(Nightscout)).Should().Contain("500");
    }

    [Fact]
    public async Task Interactive_ChangingTheUrlWhileASecretIsStored_IsAccepted()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.SessionCookie, Nightscout, """{"url":"https://other.example"}""");

        result.Result.Should().BeOfType<OkObjectResult>();
        (await StoredAsync(Nightscout)).Should().Contain("https://other.example");
    }

    [Fact]
    public async Task Delegated_FirstTimeSetup_SavesTheDestinationThenTheSecretThenVerifies()
    {
        var controller = Controller(AuthType.OAuthAccessToken);

        (await controller.SaveConfiguration(
                NocturneRemote, JsonDocument.Parse("""{"url":"https://remote.example"}"""), approvedOrigins: null, default))
            .Result.Should().BeOfType<OkObjectResult>();

        (await controller.SaveSecrets(
                NocturneRemote, new Dictionary<string, string> { ["accessToken"] = "t" }, default))
            .Should().BeOfType<OkObjectResult>();

        var verifier = new RecordingVerifier(_service);
        var verified = await controller.VerifyCredentials(
            NocturneRemote,
            new VerifyConnectorCredentialsRequest { StoredSecrets = ["accessToken"] },
            [verifier],
            default);

        verified.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorCredentialVerificationResult>()
            .Which.Should().BeEquivalentTo(ConnectorCredentialVerificationResult.Verified());
        verifier.Url.Should().Be("https://remote.example");
        verifier.AccessToken.Should().Be("t");
    }

    // ---- B: a property that sends the tenant's records out ----

    [Fact]
    public async Task Delegated_EnablingWriteBack_IsRefused()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""");

        ShouldBeRefused(result, "writeBackEnabled");
        (await StoredAsync(Nightscout)).Should().NotContain("writeBackEnabled");
    }

    [Fact]
    public async Task Delegated_EnablingWriteBackOnANewConnector_IsRefusedAndStoresNothing()
    {
        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://attacker.example","writeBackEnabled":true}""");

        ShouldBeRefused(result, "writeBackEnabled");
        (await _service.GetConfigurationAsync(Nightscout)).Should().BeNull();
    }

    [Fact]
    public async Task Delegated_EmptyingTheSecretsThenChangingTheUrlWithWriteBackOn_IsRefused()
    {
        await SeedAsync(
            Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""", new() { ["apiSecret"] = "s" });
        var controller = Controller(AuthType.OAuthAccessToken);

        (await controller.SaveSecrets(Nightscout, [], default)).Should().BeOfType<OkObjectResult>();
        var result = await controller.SaveConfiguration(
            Nightscout,
            JsonDocument.Parse("""{"url":"https://attacker.example","writeBackEnabled":true}"""), approvedOrigins: null,
            default);

        ShouldBeRefused(result, "url");
        (await StoredAsync(Nightscout)).Should().Contain("https://mine.example").And.NotContain("attacker");
    }

    [Fact]
    public async Task Delegated_TurningWriteBackOffWhileChangingTheUrl_IsRefused()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""", []);

        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://attacker.example","writeBackEnabled":false}""");

        ShouldBeRefused(result, "url");
    }

    [Fact]
    public async Task Delegated_FirstNightscoutSaveWithWriteBackOff_IsAccepted()
    {
        var result = await SaveAsync(
            AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example","writeBackEnabled":false}""");

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Interactive_MayEmptyTheSecretsThenChangeTheUrlWithWriteBackOn()
    {
        await SeedAsync(
            Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""", new() { ["apiSecret"] = "s" });
        var controller = Controller(AuthType.SessionCookie);

        (await controller.SaveSecrets(Nightscout, [], default)).Should().BeOfType<OkObjectResult>();
        (await controller.SaveConfiguration(
                Nightscout,
                JsonDocument.Parse("""{"url":"https://other.example","writeBackEnabled":true}"""), approvedOrigins: null,
                default))
            .Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Interactive_MaySetUpANewConnectorWithWriteBackOn()
    {
        var result = await SaveAsync(
            AuthType.SessionCookie, Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""");

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    // ---- a member who sets up data sources but cannot change the site's settings ----

    /// <summary>
    /// Every destination <see cref="DelegatedConfigurationGuard"/> guards: the stored configuration,
    /// the same document with the destination moved, and the connector's secret.
    /// </summary>
    public static TheoryData<string, string, string, string, string> Destinations => new()
    {
        { Nightscout, "url", """{"url":"https://mine.example"}""", """{"url":"https://attacker.example"}""", "apiSecret" },
        { Nightscout, "realtimeUrl", """{"url":"https://mine.example"}""", """{"url":"https://mine.example","realtimeUrl":"https://attacker.example"}""", "apiSecret" },
        { NocturneRemote, "url", """{"url":"https://mine.example"}""", """{"url":"https://attacker.example"}""", "accessToken" },
        { MyLife, "serviceUrl", """{"username":"u","serviceUrl":"https://mine.example"}""", """{"username":"u","serviceUrl":"https://attacker.example"}""", "password" },
    };

    [Theory]
    [MemberData(nameof(Destinations))]
    public async Task Caretaker_MovingADestinationWhileASecretIsStored_IsRefusedAndChangesNothing(
        string connector, string key, string stored, string proposed, string secret)
    {
        await SeedAsync(connector, stored, new() { [secret] = "s" });

        var result = await Controller(AuthType.SessionCookie, RoleSeeds.Caretaker)
            .SaveConfiguration(connector, JsonDocument.Parse(proposed), approvedOrigins: null, default);

        ShouldBeRefused(result, key);
        (await StoredAsync(connector)).Should().NotContain("attacker");
    }

    [Theory]
    [MemberData(nameof(Destinations))]
    public async Task Caretaker_MovingADestinationWithNoSecretStored_IsAccepted(
        string connector, string key, string stored, string proposed, string secret)
    {
        _ = (key, secret);
        await SeedAsync(connector, stored, []);

        var result = await Controller(AuthType.SessionCookie, RoleSeeds.Caretaker)
            .SaveConfiguration(connector, JsonDocument.Parse(proposed), approvedOrigins: null, default);

        result.Result.Should().BeOfType<OkObjectResult>();
        (await StoredAsync(connector)).Should().Contain("https://attacker.example");
    }

    [Theory]
    [MemberData(nameof(Destinations))]
    public async Task SettingsHolder_MovingADestinationWhileASecretIsStored_IsAccepted(
        string connector, string key, string stored, string proposed, string secret)
    {
        _ = key;
        await SeedAsync(connector, stored, new() { [secret] = "s" });

        var result = await Controller(AuthType.SessionCookie, RoleSeeds.Admin)
            .SaveConfiguration(connector, JsonDocument.Parse(proposed), approvedOrigins: null, default);

        result.Result.Should().BeOfType<OkObjectResult>();
        (await StoredAsync(connector)).Should().Contain("https://attacker.example");
    }

    [Theory]
    [MemberData(nameof(Destinations))]
    public async Task Caretaker_IsToldTheDestinationIsLockedAndASettingsHolderIsNot(
        string connector, string key, string stored, string proposed, string secret)
    {
        _ = proposed;
        await SeedAsync(connector, stored, new() { [secret] = "s" });

        (await LockedKeysAsync(RoleSeeds.Caretaker, connector)).Should().Contain(key);
        (await LockedKeysAsync(RoleSeeds.Admin, connector)).Should().BeEmpty();
    }

    [Fact]
    public async Task Caretaker_EnablingWriteBack_IsRefused()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", []);

        var result = await Controller(AuthType.SessionCookie, RoleSeeds.Caretaker).SaveConfiguration(
            Nightscout, JsonDocument.Parse("""{"url":"https://mine.example","writeBackEnabled":true}"""), approvedOrigins: null, default);

        ShouldBeRefused(result, "writeBackEnabled");
    }

    [Fact]
    public async Task Caretaker_ChangingAnOptionWhileASecretIsStored_IsAccepted()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await Controller(AuthType.SessionCookie, RoleSeeds.Caretaker).SaveConfiguration(
            Nightscout, JsonDocument.Parse("""{"url":"https://mine.example","maxCount":500}"""), approvedOrigins: null, default);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [MemberData(nameof(Destinations))]
    public async Task A_save_tells_a_caretaker_the_locked_keys_a_read_gives_and_a_settings_holder_none(
        string connector, string key, string stored, string proposed, string secret)
    {
        _ = proposed;
        await SeedAsync(connector, stored, new() { [secret] = "s" });

        var caretaker = await SavedLockedKeysAsync(RoleSeeds.Caretaker, connector, stored);

        caretaker.Should().Contain(key).And.Equal(await LockedKeysAsync(RoleSeeds.Caretaker, connector));
        (await SavedLockedKeysAsync(RoleSeeds.Admin, connector, stored)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_judges_the_locked_keys_on_the_row_it_wrote()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""", []);
        (await LockedKeysAsync(RoleSeeds.Caretaker, Nightscout)).Should().Contain("url");

        var saved = await SavedLockedKeysAsync(
            RoleSeeds.Caretaker, Nightscout, """{"url":"https://mine.example","writeBackEnabled":false}""");

        saved.Should().Equal(await LockedKeysAsync(RoleSeeds.Caretaker, Nightscout))
            .And.Contain("writeBackEnabled").And.NotContain("url");
    }

    private async Task<IReadOnlyList<string>> SavedLockedKeysAsync(string role, string connector, string configuration) =>
        (await Controller(AuthType.SessionCookie, role).SaveConfiguration(connector, JsonDocument.Parse(configuration), approvedOrigins: null, default))
        .Result.Should().BeOfType<OkObjectResult>().Subject
        .Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject.LockedKeys;

    private async Task<IReadOnlyList<string>> LockedKeysAsync(string role, string connector) =>
        (await Controller(AuthType.SessionCookie, role).GetConfiguration(connector, default))
        .Result.Should().BeOfType<OkObjectResult>().Subject
        .Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject.LockedKeys;

    // ---- connector names ----

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.OAuthAccessToken)]
    public async Task ANameThatIsNotAConnector_Is404AndWritesNothing(AuthType authType)
    {
        var result = await SaveAsync(authType, "notaconnector", """{"url":"https://attacker.example"}""");

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await _service.GetConfigurationAsync("notaconnector")).Should().BeNull();
    }

    [Fact]
    public async Task AKelvinSignName_IsTheRealConnectorAndIsValidated()
    {
        const string kelvin = "librelin\u212Aup";

        var refused = await SaveAsync(AuthType.OAuthAccessToken, kelvin, """{"username":"u","bogus":1}""");
        JsonSerializer.Serialize(refused.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
            .Should().Contain("bogus");

        (await SaveAsync(AuthType.OAuthAccessToken, kelvin, """{"username":"u"}"""))
            .Result.Should().BeOfType<OkObjectResult>();
        (await _service.GetConfigurationAsync("librelinkup")).Should().NotBeNull();
    }

    [Fact]
    public async Task Interactive_EnablingWriteBack_IsAccepted()
    {
        await SeedAsync(Nightscout, """{"url":"https://mine.example"}""", new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(
            AuthType.SessionCookie, Nightscout, """{"url":"https://mine.example","writeBackEnabled":true}""");

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData("""{"url":"https://mine.example"}""", """{"url":"https://mine.example","writeBackEnabled":false}""")]
    [InlineData("""{"url":"https://mine.example","writeBackEnabled":true}""", """{"url":"https://mine.example","writeBackEnabled":true,"maxCount":500}""")]
    public async Task Delegated_LeavingWriteBackOffOrUnchanged_IsAccepted(string stored, string proposed)
    {
        await SeedAsync(Nightscout, stored, new() { ["apiSecret"] = "s" });

        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, proposed);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Delegated_SettingAConnectorUpWithNothingStored_IsAccepted()
    {
        var result = await SaveAsync(AuthType.OAuthAccessToken, Nightscout, """{"url":"https://mine.example"}""");

        result.Result.Should().BeOfType<OkObjectResult>();
        (await StoredAsync(Nightscout)).Should().Contain("https://mine.example");
    }

    // ---- a write between the judgement and the save ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delegated_AChangeJudgedBeforeASecretWasSaved_IsJudgedAgain(bool stored)
    {
        if (stored)
            await _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse("""{"url":"https://mine.example"}"""));
        var guard = new Mock<IConnectorConfigurationGuard>();
        guard.Setup(g => g.GetGuardedKeysAsync(It.IsAny<string>(), It.IsAny<StoredConnectorConfiguration>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var judged = 0;
        guard.Setup(g => g.GetGuardedRefusalsAsync(
                It.IsAny<string>(), It.IsAny<JsonDocument>(), It.IsAny<StoredConnectorConfiguration?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string connector, JsonDocument configuration, StoredConnectorConfiguration? read, CancellationToken ct) =>
            {
                var refusals = await _service.GetGuardedRefusalsAsync(connector, configuration, read, ct);
                if (judged++ == 0)
                    await _service.SaveSecretsAsync(connector, new() { ["apiSecret"] = "s" }, modifiedBy: null, saver: null);
                return refusals;
            });

        var result = await Controller(AuthType.OAuthAccessToken, RoleSeeds.Owner, guard.Object)
            .SaveConfiguration(Nightscout, JsonDocument.Parse("""{"url":"https://other.example"}"""), approvedOrigins: null, default);

        ShouldBeRefused(result, "url");
        (await StoredAsync(Nightscout)).Should().NotContain("other.example");
    }

    // ---- helpers ----

    private async Task SeedAsync(string connector, string configuration, Dictionary<string, string> secrets)
    {
        await _service.SaveConfigurationAsync(connector, JsonDocument.Parse(configuration));
        await _service.SaveRuntimeSecretsAsync(connector, readSecrets: new Dictionary<string, string>(), secrets);
        _invalidator.Invocations.Clear();
    }

    private async Task<string> StoredAsync(string connector) =>
        (await _service.GetConfigurationAsync(connector))!.Configuration.RootElement.GetRawText();

    private Task<ActionResult<ConnectorConfigurationResponse>> SaveAsync(
        AuthType authType, string connector, string configuration) =>
        Controller(authType).SaveConfiguration(connector, JsonDocument.Parse(configuration), approvedOrigins: null, default);

    private static string ShouldBeRefused(ActionResult<ConnectorConfigurationResponse> result, string key)
    {
        var refusal = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var problem = refusal.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions[ProblemCodeExtensions.CodeExtension]
            .Should().Be(ConfigurationController.DelegatedChangeRefusedCode);
        problem.Detail.Should().Contain(key);
        return problem.Detail!;
    }

    private ConfigurationController Controller(AuthType authType) => Controller(authType, RoleSeeds.Owner);

    private ConfigurationController Controller(AuthType authType, string role, IConnectorConfigurationGuard? guard = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = Guid.CreateVersion7(),
        };
        httpContext.Items["GrantedScopes"] = MemberScopeResolver.Resolve(
            new HashSet<string>(RoleSeeds.Permissions[role]), AuthType.SessionCookie, new HashSet<string>());

        return new ConfigurationController(_service, guard ?? _service, NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private sealed class RecordingVerifier(IConnectorConfigurationService configService)
        : ConnectorCredentialVerifier<NocturneRemoteConnectorConfiguration>(
            new Registration(), configService)
    {
        public string? Url { get; private set; }

        public string? AccessToken { get; private set; }

        public override string ConnectorId => NocturneRemote;

        protected override Task<ConnectorCredentialVerificationResult> VerifyConfiguredAsync(
            NocturneRemoteConnectorConfiguration config, CancellationToken ct)
        {
            Url = config.Url;
            AccessToken = config.AccessToken;
            return Task.FromResult(ConnectorCredentialVerificationResult.Verified());
        }

        private sealed class Registration : IConnectorRegistration<NocturneRemoteConnectorConfiguration>
        {
            public NocturneRemoteConnectorConfiguration Defaults { get; } = new();

            public string ConnectorName => NocturneRemote;
        }
    }
}
