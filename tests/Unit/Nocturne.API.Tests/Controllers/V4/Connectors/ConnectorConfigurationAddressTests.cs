using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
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
        new ConnectorConfigurationRepository(_dbContext.AsFactory()),
        new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off),
        new OAuthGrantRepository(_dbContext.AsFactory()),
        encryption,
        Mock.Of<ISignalRBroadcastService>(),
        Mock.Of<IAuditContext>(),
        new ConfigurationBuilder().Build(),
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
        await _service.SaveRuntimeSecretsAsync(Nightscout, new Dictionary<string, string> { ["apiSecret"] = "s" });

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
        await _service.SaveRuntimeSecretsAsync(Nightscout, new Dictionary<string, string> { ["apiSecret"] = "s" });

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
        ConnectorAddressStore.Ciphertexts(row.EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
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
        ConnectorAddressStore.Ciphertexts(row.EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + StoredUrl);
    }

    [Fact]
    public async Task A_save_that_clears_the_optional_address_drops_its_ciphertext()
    {
        await SeedAsync();

        await SaveAsync(AuthType.SessionCookie, RoleSeeds.Owner, """{"realtimeUrl":""}""");

        ConnectorAddressStore.Ciphertexts((await RowAsync()).EncryptedAddressesJson).Keys.Should().Equal("url");
    }

    [Theory]
    [InlineData("https://mine.example/s3cr3t")]
    [InlineData("https://mine.example/?token=synthetic-token")]
    public async Task Without_encryption_a_save_of_an_address_with_a_hidden_part_is_refused(string url)
    {
        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption)
            .SaveConfiguration(Nightscout, JsonDocument.Parse(JsonSerializer.Serialize(new { url })), default);

        var refusal = saved.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        refusal.Value.Should().BeOfType<ProblemDetails>().Subject
            .Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(V4Problems.SecretEncryptionNotConfiguredCode);
        (await _service.GetConfigurationAsync(Nightscout)).Should().BeNull();
    }

    [Fact]
    public async Task Without_encryption_an_address_with_nothing_after_its_origin_is_stored_as_sent()
    {
        var saved = await Controller(AuthType.SessionCookie, RoleSeeds.Owner, _serviceWithoutEncryption)
            .SaveConfiguration(Nightscout, JsonDocument.Parse("""{"url":"http://mine.example:1337"}"""), default);

        saved.Result.Should().BeOfType<OkObjectResult>();
        var row = await RowAsync();
        JsonDocument.Parse(row.ConfigurationJson).RootElement.GetProperty("url").GetString().Should().Be("http://mine.example:1337");
        row.EncryptedAddressesJson.Should().BeNull();
    }

    [Fact]
    public async Task A_row_stored_before_the_encrypted_store_reads_its_address_from_the_configuration()
    {
        await SeedPlaintextAsync();

        (await StoredAsync()).GetProperty("url").GetString().Should().Be(StoredUrl);
    }

    [Fact]
    public async Task A_row_stored_before_the_encrypted_store_is_still_shown_without_its_path()
    {
        await SeedPlaintextAsync();

        var read = await Controller(AuthType.SessionCookie, RoleSeeds.Owner).GetConfiguration(Nightscout, default);

        Configuration(read).GetRawText().Should().NotContain(PathSecret).And.NotContain("synthetic-token");
    }

    private Task SeedAsync() => _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Stored));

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
        Controller(authType, role).SaveConfiguration(Nightscout, JsonDocument.Parse(configuration), default);

    private ConfigurationController Controller(AuthType authType, string role, ConnectorConfigurationService? service = null)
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

        return new ConfigurationController(service ?? _service, NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }
}
