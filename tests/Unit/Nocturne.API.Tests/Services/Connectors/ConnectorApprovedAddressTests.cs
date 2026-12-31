using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Covers <see cref="ApprovedAddresses"/>: a connector's address is approved while it is of an origin on a
/// private network that a platform administrator approved with a save.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectorApprovedAddressTests : IDisposable
{
    private const string Nightscout = "nightscout";
    private const string Home = "http://192.168.1.20:1337";
    private const string Named = "http://nightscout.example";
    private const string Other = "http://10.0.0.5";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly NocturneDbContext _context;
    private readonly ConnectorConfigurationRepository _configurations;
    private readonly TestAuditActor _caller = new();
    private readonly ConnectorConfigurationService _service;
    private readonly ConnectorConfigurationService _onlySiteService;

    /// <summary>What the name of <see cref="Named"/> answers with now.</summary>
    private string[] _answers = [];

    public ConnectorApprovedAddressTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);
        var tenantId = Guid.CreateVersion7();
        _context = _db.CreateContext(tenantId);
        if (!_context.Tenants.Any(t => t.Id == tenantId))
        {
            _context.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "approved", DisplayName = "Approved" });
            _context.SaveChanges();
        }

        _configurations = new ConnectorConfigurationRepository(_context.AsFactory(), time: TimeProvider.System);
        _service = Service(tenantId, onlySite: false);
        _onlySiteService = Service(tenantId, onlySite: true);
    }

    private ConnectorConfigurationService Service(Guid tenantId, bool onlySite) =>
        new(
            _configurations,
            new SubjectRepository(_context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_context.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            _caller,
            SettableTenantAccessor.Resolved(tenantId),
            new ConfigurationBuilder().Build(),
            onlySite ? FixedOnlySite.Yes : FixedOnlySite.No,
            new PrivateOrigins((_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([.. _answers.Select(IPAddress.Parse)])),
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private async Task<IReadOnlyCollection<string>> SaveAsync(object configuration, bool platformAdmin, params string[] approve)
    {
        _caller.IsPlatformAdmin = platformAdmin;
        var saved = await _service.SaveConfigurationAsync(Nightscout, JsonSerializer.SerializeToDocument(configuration), approvedOrigins: approve);
        _context.ChangeTracker.Clear();
        var read = (await _service.GetConfigurationAsync(Nightscout))!.ApprovedOrigins;
        saved.Response.ApprovedOrigins.Should().Equal(read);
        return read;
    }

    [Fact]
    public async Task A_platform_administrator_gives_the_approval_by_naming_the_address_and_a_member_gives_none()
    {
        (await SaveAsync(new { url = Home }, platformAdmin: false, Home)).Should().BeEmpty();
        (await SaveAsync(new { url = Home, maxCount = 500 }, platformAdmin: true)).Should().BeEmpty();
        (await SaveAsync(new { url = Home }, platformAdmin: true, Other)).Should().BeEmpty();
        (await SaveAsync(new { url = Home }, platformAdmin: true, Home)).Should().Equal(Home);
    }

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData]
    public async Task An_address_that_is_not_private_at_the_save_is_not_approved_when_it_is_later(params string[] answers)
    {
        _answers = answers;
        await SaveAsync(new { url = Named }, platformAdmin: true, Named);

        _answers = ["192.168.1.20"];

        (await SaveAsync(new { url = Named }, platformAdmin: false)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("192.168.1.20", "10.0.0.5")]
    [InlineData("192.168.1.20", "93.184.216.34")]
    public async Task A_name_with_several_addresses_is_approved_when_one_is_private(params string[] answers)
    {
        _answers = answers;

        (await SaveAsync(new { url = Named }, platformAdmin: true, Named)).Should().Equal(Named);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("93.184.216.34")]
    [InlineData]
    public async Task An_approved_name_that_moves_or_does_not_answer_keeps_the_approval_at_the_next_save(params string[] answers)
    {
        _answers = ["192.168.1.20"];
        await SaveAsync(new { url = Named }, platformAdmin: true, Named);

        _answers = answers;

        (await SaveAsync(new { url = Named }, platformAdmin: false)).Should().Equal(Named);
        (await SaveAsync(new { url = Named }, platformAdmin: true)).Should().Equal(Named);
    }

    [Fact]
    public async Task A_platform_administrator_who_saves_another_address_ends_the_approval_of_the_one_before()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);
        _answers = ["93.184.216.34"];
        await SaveAsync(new { url = Named }, platformAdmin: true, Named);

        (await SaveAsync(new { url = Home }, platformAdmin: false)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_member_who_changes_another_setting_keeps_the_approval()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);

        (await SaveAsync(new { url = Home + "/ns", maxCount = 500 }, platformAdmin: false)).Should().Equal(Home);
    }

    [Theory]
    [InlineData("http://192.168.1.21:1337")]
    [InlineData("http://192.168.1.20:5432")]
    [InlineData("https://192.168.1.20:1337")]
    public async Task A_member_who_names_another_origin_has_no_approval(string url)
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);

        (await SaveAsync(new { url }, platformAdmin: false)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_address_a_member_adds_has_no_approval_beside_the_one_that_has()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);

        (await SaveAsync(new { url = Home, realtimeUrl = Other }, platformAdmin: false)).Should().Equal(Home);
        (await SaveAsync(new { url = Home, realtimeUrl = Other }, platformAdmin: true, Other)).Should().BeEquivalentTo(Home, Other);
    }

    private async Task<IReadOnlyList<string>> ToApproveAsync(
        object configuration, bool platformAdmin = true, ConnectorConfigurationService? service = null)
    {
        _caller.IsPlatformAdmin = platformAdmin;
        service ??= _service;
        return await service.GetOriginsToApproveAsync(
            Nightscout, JsonSerializer.SerializeToDocument(configuration), await service.GetStoredAsync(Nightscout), CancellationToken.None);
    }

    [Fact]
    public async Task Only_a_platform_administrator_on_a_server_with_several_sites_is_asked()
    {
        (await ToApproveAsync(new { url = Home + "/ns", realtimeUrl = Other })).Should().BeEquivalentTo(Home, Other);
        (await ToApproveAsync(new { url = Home }, platformAdmin: false)).Should().BeEmpty();
        (await ToApproveAsync(new { url = Home }, service: _onlySiteService)).Should().BeEmpty();

        _answers = ["93.184.216.34"];
        (await ToApproveAsync(new { url = Named })).Should().BeEmpty();
    }

    [Fact]
    public async Task An_approved_address_is_not_asked_about_again_and_another_one_is()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);

        (await ToApproveAsync(new { url = Home, maxCount = 500 })).Should().BeEmpty();
        (await ToApproveAsync(new { url = Home, realtimeUrl = Other })).Should().Equal(Other);
        (await ToApproveAsync(new { url = Other })).Should().Equal(Other);
    }

    [Fact]
    public async Task An_address_that_a_member_saved_is_asked_about()
    {
        await SaveAsync(new { url = Home }, platformAdmin: false);

        (await ToApproveAsync(new { url = Home, maxCount = 500 })).Should().Equal(Home);
    }

    [Fact]
    public async Task A_cleared_run_state_keeps_the_approval()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);

        await _configurations.ClearStateAsync(Nightscout, ConnectorStateSlots.Vendor, CancellationToken.None);
        _context.ChangeTracker.Clear();

        (await _service.GetConfigurationAsync(Nightscout))!.ApprovedOrigins.Should().Equal(Home);
    }

    [Fact]
    public async Task A_deleted_configuration_takes_the_approval_with_it()
    {
        await SaveAsync(new { url = Home }, platformAdmin: true, Home);
        await _service.DeleteConfigurationAsync(Nightscout);

        (await SaveAsync(new { url = Home }, platformAdmin: false)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"approved-addresses":"x"}""")]
    [InlineData("""{"approved-addresses":null}""")]
    [InlineData("""{"approved-addresses":[]}""")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData(null)]
    public void What_does_not_read_as_an_approval_approves_nothing(string? state) =>
        ApprovedAddresses.Among(state, [Home]).Should().BeEmpty();
}
