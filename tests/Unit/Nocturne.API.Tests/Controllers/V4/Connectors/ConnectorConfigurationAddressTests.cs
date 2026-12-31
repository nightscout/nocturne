using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// The path or query of a connector's address can be the credential, so a read gives only its
/// shown form, and a save keeps the stored address unless it names a new one
/// (<see cref="ConnectorAddresses"/>).
/// </summary>
public class ConnectorConfigurationAddressTests : IDisposable
{
    private const string Nightscout = "Nightscout";
    private const string PathSecret = "AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";
    private const string StoredUrl = $"https://mine.example/{PathSecret}/?token=synthetic-token";
    private const string ShortPathSecret = "s3cr3t";
    private const string StoredRealtimeUrl = $"https://live.example:8443/{ShortPathSecret}";

    private static readonly string Stored =
        JsonSerializer.Serialize(new { url = StoredUrl, realtimeUrl = StoredRealtimeUrl, maxCount = 1000 });

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly ConnectorConfigurationService _service;
    private readonly ConnectorConfigurationService _serviceWithoutEncryption;
    private readonly ListLogger<ConfigurationController> _logger = new();

    public ConnectorConfigurationAddressTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = tenantId,
            Slug = "addresses",
            DisplayName = "Addresses",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _service = Service(new MarkingSecrets());
        _serviceWithoutEncryption = Service(new MarkingSecrets(configured: false));
    }

    private ConnectorConfigurationService Service(ISecretEncryptionService encryption) => new(
        new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
        new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
        new OAuthGrantRepository(_dbContext.AsFactory()),
        encryption,
        Mock.Of<ISignalRBroadcastService>(),
        new TestAuditActor(),
        Mock.Of<ITenantAccessor>(),
        new ConfigurationBuilder().Build(),
        FixedOnlySite.Yes,
        NoPrivateOrigins.Instance,
        Mock.Of<IHostEnvironment>(),
        [],
        TimeProvider.System,
        NullLogger<ConnectorConfigurationService>.Instance);

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task The_schema_marks_each_address_and_nothing_else()
    {
        var schema = await _service.GetSchemaAsync(Nightscout);

        schema.RootElement.GetProperty("properties").EnumerateObject()
            .Where(property => property.Value.TryGetProperty(ConnectorAddresses.SchemaMarker, out var marker)
                && marker.ValueKind == JsonValueKind.True)
            .Select(property => property.Name)
            .Should().BeEquivalentTo("url", "realtimeUrl");
    }

    [Fact]
    public async Task A_read_gives_each_address_as_its_host_with_no_path()
    {
        await SeedAsync();

        var read = await Controller(AuthType.SessionCookie, RoleSeeds.Owner).GetConfiguration(Nightscout, default);

        var configuration = Configuration(read);
        configuration.GetProperty("url").GetString().Should().Be("mine.example/…");
        configuration.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443/…");
        configuration.GetRawText().Should().NotContain(PathSecret).And.NotContain(ShortPathSecret).And.NotContain("synthetic-token");
    }

    [Fact]
    public async Task A_save_answers_with_each_address_as_its_host_with_no_path()
    {
        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, Stored);

        var configuration = Configuration(saved);
        configuration.GetProperty("url").GetString().Should().Be("mine.example/…");
        configuration.GetRawText().Should().NotContain(PathSecret).And.NotContain(ShortPathSecret).And.NotContain("synthetic-token");
        (await StoredAsync()).GetProperty("url").GetString().Should().Be(StoredUrl);
    }

    [Theory]
    [InlineData("""{"maxCount":500}""")]
    [InlineData("""{"url":"","maxCount":500}""")]
    [InlineData("""{"url":"  ","maxCount":500}""")]
    [InlineData("""{"url":null,"maxCount":500}""")]
    public async Task A_save_that_names_no_new_url_keeps_both_stored_addresses(string proposed)
    {
        await SeedAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, proposed);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var stored = await StoredAsync();
        stored.GetProperty("url").GetString().Should().Be(StoredUrl);
        stored.GetProperty("realtimeUrl").GetString().Should().Be(StoredRealtimeUrl);
        stored.GetProperty("maxCount").GetInt32().Should().Be(500);
    }

    [Fact]
    public async Task A_save_that_names_a_new_address_stores_it()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"url":"https://other.example/ns"}""");

        var stored = await StoredAsync();
        stored.GetProperty("url").GetString().Should().Be("https://other.example/ns");
        stored.GetProperty("realtimeUrl").GetString().Should().Be(StoredRealtimeUrl);
    }

    [Fact]
    public async Task A_save_that_sends_a_blank_realtime_url_clears_it()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"realtimeUrl":""}""");

        var stored = await StoredAsync();
        stored.GetProperty("realtimeUrl").GetString().Should().BeEmpty();
        stored.GetProperty("url").GetString().Should().Be(StoredUrl);
    }

    [Fact]
    public async Task A_sent_address_is_stored_as_sent_even_when_it_reads_as_the_shown_form()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"url":"mine.example/…"}""");

        (await StoredAsync()).GetProperty("url").GetString().Should().Be("mine.example/…");
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken, RoleSeeds.Owner)]
    [InlineData(AuthType.SessionCookie, RoleSeeds.Caretaker)]
    public async Task A_guarded_caller_who_leaves_the_addresses_out_is_not_refused(AuthType authType, string role)
    {
        await SeedAsync();
        await _service.SaveRuntimeSecretsAsync(
            Nightscout, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["apiSecret"] = "s" });

        var saved = await SaveAsync(authType, role, """{"maxCount":500}""");

        saved.Result.Should().BeOfType<OkObjectResult>();
        var stored = await StoredAsync();
        stored.GetProperty("url").GetString().Should().Be(StoredUrl);
        stored.GetProperty("realtimeUrl").GetString().Should().Be(StoredRealtimeUrl);
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken, RoleSeeds.Owner)]
    [InlineData(AuthType.SessionCookie, RoleSeeds.Caretaker)]
    public async Task A_guarded_caller_who_sends_a_blank_realtime_url_is_refused(AuthType authType, string role)
    {
        await SeedAsync();
        await _service.SaveRuntimeSecretsAsync(
            Nightscout, readSecrets: new Dictionary<string, string>(), new Dictionary<string, string> { ["apiSecret"] = "s" });

        var saved = await SaveAsync(authType, role, """{"realtimeUrl":""}""");

        var refusal = saved.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refusal.Value.Should().BeOfType<ProblemDetails>().Subject
            .Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(ConfigurationController.DelegatedChangeRefusedCode);
        (await StoredAsync()).GetProperty("realtimeUrl").GetString().Should().Be(StoredRealtimeUrl);
    }

    [Fact]
    public async Task A_save_stores_each_address_encrypted_and_only_its_shown_form_in_the_configuration()
    {
        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, Stored);

        var row = await RowAsync();
        row.ConfigurationJson.Should().NotContain(PathSecret).And.NotContain(ShortPathSecret).And.NotContain("synthetic-token");
        var configuration = JsonDocument.Parse(row.ConfigurationJson).RootElement;
        configuration.GetProperty("url").GetString().Should().Be("mine.example/…");
        configuration.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443/…");
        configuration.GetProperty("maxCount").GetInt32().Should().Be(1000);
        SecretMap.Parse(row.EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + StoredUrl,
            ["realtimeUrl"] = MarkingSecrets.Mark + StoredRealtimeUrl,
        });
        row.SecretsJson.Should().Be("{}", "an address is not a secret the connector holds");
    }

    [Fact]
    public async Task A_save_that_names_no_new_url_keeps_the_stored_address_encrypted()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"maxCount":500}""");

        var row = await RowAsync();
        row.ConfigurationJson.Should().NotContain(PathSecret);
        SecretMap.Parse(row.EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + StoredUrl);
    }

    [Fact]
    public async Task A_save_that_clears_the_optional_address_drops_its_ciphertext()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"realtimeUrl":""}""");

        SecretMap.Parse((await RowAsync()).EncryptedAddressesJson).Keys.Should().Equal("url");
    }

    [Theory]
    [InlineData("https://mine.example/s3cr3t")]
    [InlineData("https://mine.example/?token=synthetic-token")]
    public async Task Without_encryption_a_save_of_an_address_with_a_hidden_part_is_refused(string url)
    {
        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption)
            .SaveConfiguration(Nightscout, JsonDocument.Parse(JsonSerializer.Serialize(new { url })), approvedOrigins: null, default);

        var refusal = saved.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        refusal.Value.Should().BeOfType<ProblemDetails>().Subject
            .Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(ConfigurationController.AddressNeedsEncryptionCode);
        var problem = (ProblemDetails)refusal.Value!;
        problem.Detail.Should().Be(
            "Nocturne cannot save an address with a path, a query or a user name until secret encryption is configured.");
        problem.Title.Should().Be("Bad Request");
        _logger.WarningEvents.Should().ContainSingle().Which.Properties.Should().Contain("ConnectorName", Nightscout);
        (await _service.GetConfigurationAsync(Nightscout)).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"maxCount":500}""")]
    [InlineData("""{"url":"","maxCount":500}""")]
    public async Task After_a_key_change_a_save_that_keeps_the_unreadable_url_is_refused_and_the_connector_stays_reported(string proposed)
    {
        await SeedUnreadableUrlAsync();
        var before = await RowAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, proposed);

        var refusal = saved.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        refusal.Value.Should().BeOfType<ProblemDetails>().Subject
            .Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(ConfigurationController.AddressUnreadableCode);
        var problem = (ProblemDetails)refusal.Value!;
        problem.Detail.Should().Be("Nocturne cannot read the stored address in url. Enter the full address again.");
        problem.Title.Should().Be("Bad Request");
        var row = await RowAsync();
        row.ConfigurationJson.Should().Be(before.ConfigurationJson);
        row.EncryptedAddressesJson.Should().Be(before.EncryptedAddressesJson);
        (await ScanAsync()).Connectors.Select(c => c.ConnectorName).Should().Equal("nightscout");
    }

    [Fact]
    public async Task A_save_that_keeps_an_unreadable_required_and_optional_address_names_only_the_required_one()
    {
        await SeedAsync();
        await SetEncryptedAddressesAsync(new Dictionary<string, string>
        {
            ["url"] = "previous-key:" + StoredUrl,
            ["realtimeUrl"] = "previous-key:" + StoredRealtimeUrl,
        });
        var before = await RowAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"maxCount":500}""");

        saved.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject
            .Detail.Should().Be("Nocturne cannot read the stored address in url. Enter the full address again.");
        _logger.WarningEvents.Should().ContainSingle().Which.Properties.Should()
            .Contain("ConnectorName", Nightscout).And.Contain("Fields", "url");
        (await RowAsync()).EncryptedAddressesJson.Should().Be(before.EncryptedAddressesJson);
    }

    [Fact]
    public async Task A_save_that_keeps_two_unreadable_required_addresses_names_both_in_the_refusal_and_the_log()
    {
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.GetBoundKeysAsync(Nightscout, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Type> { ["first"] = typeof(string), ["second"] = typeof(string) });
        service.Setup(s => s.GetSchemaAsync(Nightscout, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonDocument.Parse("""
                {"properties":{"first":{"type":"string","x-address":true},"second":{"type":"string","x-address":true}},
                 "required":["first","second"]}
                """));
        service.Setup(s => s.GetStoredAsync(Nightscout, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredConnectorConfiguration(
                new ConnectorConfigurationResponse { UnreadableAddresses = ["first", "second"] },
                [new UnreadableAddress("first", "previous-key:a"), new UnreadableAddress("second", "previous-key:b")],
                false));

        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, service.Object)
            .SaveConfiguration(Nightscout, JsonDocument.Parse("{}"), approvedOrigins: null, default);

        saved.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject
            .Detail.Should().Be("Nocturne cannot read the stored address in first, second. Enter the full address again.");
        _logger.WarningEvents.Should().ContainSingle().Which.Properties.Should().Contain("Fields", "first, second");
    }

    [Fact]
    public async Task After_a_key_change_a_save_that_leaves_the_unreadable_optional_address_out_keeps_its_ciphertext()
    {
        var previous = await SeedUnreadableRealtimeUrlAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"maxCount":500}""");

        saved.Result.Should().BeOfType<OkObjectResult>();
        SecretMap.Parse((await RowAsync()).EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + StoredUrl,
            ["realtimeUrl"] = previous,
        });
        var read = (await _service.GetConfigurationAsync(Nightscout))!;
        read.UnreadableAddresses.Should().Equal("realtimeUrl");
        read.Configuration.RootElement.GetProperty("maxCount").GetInt32().Should().Be(500);
        read.Configuration.RootElement.GetProperty("url").GetString().Should().Be(StoredUrl);
        _logger.WarningEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_carries_an_unreadable_address_checks_a_number_and_runs_the_guard_reads_the_row_once()
    {
        await SeedUnreadableRealtimeUrlAsync();
        var row = await _dbContext.ConnectorConfigurations.SingleAsync();
        row.ConfigurationJson = JsonSerializer.Serialize(new { url = StoredUrl, syncIntervalMinutes = 10 });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        var reads = CountingReads(out var service);

        var saved = await Controller(AuthType.OAuthAccessToken, RoleSeeds.Owner, service)
            .SaveConfiguration(Nightscout, JsonDocument.Parse("""{"syncIntervalMinutes":10}"""), approvedOrigins: null, default);

        SecretMap.Parse((await RowAsync()).EncryptedAddressesJson)["realtimeUrl"].Should().Be("previous-key:" + StoredRealtimeUrl);
        reads.Value.Should().Be(1);
        saved.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorConfigurationResponse>()
            .Which.UnreadableAddresses.Should().Equal("realtimeUrl");
    }

    [Fact]
    public async Task A_guarded_read_reads_the_row_once()
    {
        await SeedUnreadableRealtimeUrlAsync();
        var reads = CountingReads(out var service);

        var read = await Controller(AuthType.OAuthAccessToken, RoleSeeds.Owner, service).GetConfiguration(Nightscout, default);

        read.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorConfigurationResponse>()
            .Which.LockedKeys.Should().Contain("writeBackEnabled");
        reads.Value.Should().Be(1);
    }

    private StrongBox<int> CountingReads(out IConnectorConfigurationService service)
    {
        var real = new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System);
        var reads = new StrongBox<int>();
        var repository = new Mock<IConnectorConfigurationRepository>();
        repository.Setup(r => r.FindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken ct) =>
            {
                reads.Value++;
                return real.FindAsync(name, ct);
            });
        repository.Setup(r => r.SaveConfigurationUnchangedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns((string name, string json, string? addresses, string? by, DateTimeOffset? read, CancellationToken ct) =>
                real.SaveConfigurationUnchangedAsync(name, json, addresses, by, read, ct));
        service = new ConnectorConfigurationService(
            repository.Object,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
        return reads;
    }

    [Fact]
    public async Task An_unreadable_optional_address_a_save_left_out_reads_again_when_the_earlier_key_returns()
    {
        await SeedUnreadableRealtimeUrlAsync();

        (await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"maxCount":500}""")).Result
            .Should().BeOfType<OkObjectResult>();

        var read = (await Service(new MarkingSecrets(mark: "previous-key:")).GetConfigurationAsync(Nightscout))!;
        read.Configuration.RootElement.GetProperty("realtimeUrl").GetString().Should().Be(StoredRealtimeUrl);
        read.UnreadableAddresses.Should().NotContain("realtimeUrl");
    }

    [Fact]
    public async Task After_a_key_change_a_save_with_a_new_url_replaces_the_unreadable_one_and_clears_the_report()
    {
        const string newUrl = "https://mine.example/n3w-s3cr3t/?token=new-token";
        await SeedUnreadableUrlAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, JsonSerializer.Serialize(new { url = newUrl }));

        saved.Result.Should().BeOfType<OkObjectResult>();
        var row = await RowAsync();
        SecretMap.Parse(row.EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + newUrl,
            ["realtimeUrl"] = MarkingSecrets.Mark + StoredRealtimeUrl,
        });
        (await StoredAsync()).GetProperty("url").GetString().Should().Be(newUrl);
        (await ScanAsync()).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task After_a_key_change_the_unreadable_url_reads_as_blank_and_not_as_its_shown_form()
    {
        await SeedUnreadableUrlAsync();

        (await StoredAsync()).GetProperty("url").GetString().Should().BeEmpty();
        (await _service.GetStoredAsync(Nightscout))!.Unreadable.Should()
            .Equal(new UnreadableAddress("url", "previous-key:" + StoredUrl));
    }

    [Fact]
    public async Task After_a_key_change_a_read_names_each_unreadable_address_and_no_readable_one()
    {
        await SeedAsync();
        await SetEncryptedAddressesAsync(new Dictionary<string, string>
        {
            ["url"] = SecretMap.Parse((await RowAsync()).EncryptedAddressesJson)["url"],
            ["realtimeUrl"] = "previous-key:" + StoredRealtimeUrl,
        });

        var read = await Controller(AuthType.SessionCookie, RoleSeeds.Owner).GetConfiguration(Nightscout, default);

        var response = read.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject;
        response.UnreadableAddresses.Should().Equal("realtimeUrl");
        response.Configuration.RootElement.GetProperty("realtimeUrl").GetString().Should().BeEmpty();
        response.Configuration.RootElement.GetProperty("url").GetString().Should().Be("mine.example/…");
    }

    [Fact]
    public async Task A_read_of_a_connector_whose_addresses_all_decrypt_names_none_unreadable()
    {
        await SeedAsync();

        var read = await Controller(AuthType.SessionCookie, RoleSeeds.Owner).GetConfiguration(Nightscout, default);

        read.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject
            .UnreadableAddresses.Should().BeEmpty();
    }

    [Fact]
    public async Task After_a_key_change_a_save_that_clears_the_unreadable_optional_address_is_accepted()
    {
        await SeedAsync();
        var row = await RowAsync();
        await SetEncryptedAddressesAsync(new Dictionary<string, string>
        {
            ["url"] = SecretMap.Parse(row.EncryptedAddressesJson)["url"],
            ["realtimeUrl"] = "previous-key:" + StoredRealtimeUrl,
        });

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"realtimeUrl":""}""");

        saved.Result.Should().BeOfType<OkObjectResult>();
        SecretMap.Parse((await RowAsync()).EncryptedAddressesJson).Keys.Should().Equal("url");
        (await StoredAsync()).GetProperty("realtimeUrl").GetString().Should().BeEmpty();
        (await _service.GetConfigurationAsync(Nightscout))!.UnreadableAddresses.Should().BeEmpty();
        (await ScanAsync()).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task Without_encryption_an_address_with_nothing_after_its_origin_is_stored_as_sent()
    {
        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption)
            .SaveConfiguration(Nightscout, JsonDocument.Parse("""{"url":"http://mine.example:1337"}"""), approvedOrigins: null, default);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var row = await RowAsync();
        JsonDocument.Parse(row.ConfigurationJson).RootElement.GetProperty("url").GetString().Should().Be("http://mine.example:1337");
        row.EncryptedAddressesJson.Should().BeNull();
    }

    [Theory]
    [InlineData("https://mine.example:443", "https://mine.example")]
    [InlineData("http://mine.example:80/", "http://mine.example")]
    public async Task Without_encryption_an_origin_with_an_explicit_default_port_is_stored_without_the_port(
        string sent, string stored)
    {
        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption)
            .SaveConfiguration(Nightscout, JsonDocument.Parse(JsonSerializer.Serialize(new { url = sent })), approvedOrigins: null, default);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var row = await RowAsync();
        JsonDocument.Parse(row.ConfigurationJson).RootElement.GetProperty("url").GetString().Should().Be(stored);
        row.EncryptedAddressesJson.Should().BeNull();
    }

    [Fact]
    public async Task An_origin_with_an_explicit_default_port_is_encrypted_without_the_port()
    {
        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"url":"https://mine.example:443"}""");

        saved.Result.Should().BeOfType<OkObjectResult>();
        SecretMap.Parse((await RowAsync()).EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + "https://mine.example");
    }

    [Fact]
    public async Task A_row_with_missing_ciphertext_reads_as_unreadable()
    {
        await SeedPlaintextAsync();

        var read = (await _service.GetConfigurationAsync(Nightscout))!;
        read.Configuration.RootElement.GetProperty("url").GetString().Should().BeEmpty();
        read.UnreadableAddresses.Should().BeEquivalentTo("url", "realtimeUrl");
    }

    [Fact]
    public async Task A_row_stored_before_the_encrypted_store_is_still_shown_without_its_path()
    {
        await SeedPlaintextAsync();

        var read = await Controller(AuthType.SessionCookie, RoleSeeds.Owner).GetConfiguration(Nightscout, default);

        Configuration(read).GetRawText().Should().NotContain(PathSecret).And.NotContain("synthetic-token");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"url\":\"\"}")]
    public async Task A_save_that_keeps_missing_ciphertext_is_refused_without_changing_the_row(string proposed)
    {
        await SeedPlaintextAsync();
        var before = await RowAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, proposed);

        var refusal = saved.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        refusal.Value.Should().BeOfType<ProblemDetails>().Subject.Extensions[ProblemCodeExtensions.CodeExtension]
            .Should().Be(ConfigurationController.AddressUnreadableCode);
        var row = await RowAsync();
        row.ConfigurationJson.Should().Be(before.ConfigurationJson);
        row.EncryptedAddressesJson.Should().Be(before.EncryptedAddressesJson);
    }

    [Fact]
    public async Task A_save_that_keeps_only_an_optional_address_with_missing_ciphertext_is_refused()
    {
        await SeedPlaintextAsync();
        await SetEncryptedAddressesAsync(new Dictionary<string, string> { ["url"] = MarkingSecrets.Mark + StoredUrl });
        var before = await RowAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"maxCount":500}""");

        saved.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject
            .Detail.Should().Be("Nocturne cannot read the stored address in realtimeUrl. Enter the full address again.");
        var row = await RowAsync();
        row.ConfigurationJson.Should().Be(before.ConfigurationJson);
        row.EncryptedAddressesJson.Should().Be(before.EncryptedAddressesJson);
    }

    [Theory]
    [InlineData("{\"url\":\"https://new.example/synthetic-token\",\"realtimeUrl\":\"\"}", "")]
    [InlineData("{\"url\":\"https://new.example/synthetic-token\",\"realtimeUrl\":\"https://new.example/live\"}", "https://new.example/live")]
    public async Task Missing_ciphertext_can_be_replaced_or_an_optional_address_cleared(string proposed, string realtimeUrl)
    {
        await SeedPlaintextAsync();

        var saved = await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, proposed);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var read = (await _service.GetConfigurationAsync(Nightscout))!;
        read.UnreadableAddresses.Should().BeEmpty();
        read.Configuration.RootElement.GetProperty("url").GetString().Should().Be("https://new.example/synthetic-token");
        read.Configuration.RootElement.GetProperty("realtimeUrl").GetString().Should().Be(realtimeUrl);
    }

    [Fact]
    public async Task Without_encryption_saving_other_settings_keeps_the_http_origin()
    {
        var controller = Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption);
        await controller.SaveConfiguration(Nightscout, JsonDocument.Parse("""{"url":"http://mine.example:1337"}"""), approvedOrigins: null, default);

        var saved = await controller.SaveConfiguration(Nightscout, JsonDocument.Parse("""{"maxCount":500}"""), approvedOrigins: null, default);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var read = (await _serviceWithoutEncryption.GetConfigurationAsync(Nightscout))!;
        read.Configuration.RootElement.GetProperty("url").GetString().Should().Be("http://mine.example:1337");
        read.UnreadableAddresses.Should().BeEmpty();
        (await RowAsync()).EncryptedAddressesJson.Should().BeNull();
    }

    private Task SeedAsync() => _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Stored));

    private async Task SeedUnreadableUrlAsync()
    {
        await SeedAsync();
        await SetEncryptedAddressesAsync(new Dictionary<string, string>
        {
            ["url"] = "previous-key:" + StoredUrl,
            ["realtimeUrl"] = MarkingSecrets.Mark + StoredRealtimeUrl,
        });
    }

    private async Task<string> SeedUnreadableRealtimeUrlAsync()
    {
        await SeedAsync();
        var previous = "previous-key:" + StoredRealtimeUrl;
        await SetEncryptedAddressesAsync(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + StoredUrl,
            ["realtimeUrl"] = previous,
        });
        return previous;
    }

    private async Task SetEncryptedAddressesAsync(Dictionary<string, string> ciphertexts)
    {
        var row = await _dbContext.ConnectorConfigurations.SingleAsync();
        row.EncryptedAddressesJson = JsonSerializer.Serialize(ciphertexts);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    private Task<TenantUndecryptableSecrets> ScanAsync() =>
        new UndecryptableSecretScanner(
                _dbContext.AsFactory(),
                new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
                Mock.Of<IAlertRuleRepository>(rules => rules.GetChannelSecretsAsync(It.IsAny<CancellationToken>())
                    == Task.FromResult<IReadOnlyList<AlertChannelSecret>>(Array.Empty<AlertChannelSecret>())),
                Mock.Of<IRelayFallbackChannels>(f => f.ReadAsync(It.IsAny<CancellationToken>())
                    == Task.FromResult<IReadOnlyList<RelayFallbackChannel>>(Array.Empty<RelayFallbackChannel>())),
                new MarkingSecrets())
            .ScanTenantAsync(CancellationToken.None);

    private async Task SeedPlaintextAsync()
    {
        _dbContext.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _dbContext.TenantId,
            ConnectorName = Nightscout,
            ConfigurationJson = Stored,
        });
        await _dbContext.SaveChangesAsync();
    }

    private Task<ConnectorConfigurationEntity> RowAsync() =>
        _dbContext.ConnectorConfigurations.AsNoTracking().SingleAsync();

    private async Task<JsonElement> StoredAsync() =>
        (await _service.GetConfigurationAsync(Nightscout))!.Configuration.RootElement;

    private static JsonElement Configuration(ActionResult<ConnectorConfigurationResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject
            .Configuration.RootElement;

    private Task<ActionResult<ConnectorConfigurationResponse>> SaveAsync(AuthType authType, string role, string configuration) =>
        Controller(authType, role).SaveConfiguration(Nightscout, JsonDocument.Parse(configuration), approvedOrigins: null, default);

    private ConfigurationController Controller(AuthType authType, string role, IConnectorConfigurationService? service = null)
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

        return new ConfigurationController(service ?? _service, (service ?? _service) as IConnectorConfigurationGuard ?? Mock.Of<IConnectorConfigurationGuard>(), _logger)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }
}
