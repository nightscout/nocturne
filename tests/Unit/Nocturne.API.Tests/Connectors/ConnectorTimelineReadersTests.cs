using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// A connector is listed when it is enabled and its own stored settings have it read local clock
/// time through the tenant's time zone history, for at least one data type.
/// </summary>
public class ConnectorTimelineReadersTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Glooko_IsListedFromItsFullWalk()
    {
        var readers = await ReadersAsync(("glooko", "{}"));

        readers.Should().ContainSingle().Which.Should().Be(
            new ConnectorTimelineReader("glooko", "Glooko", GlookoConnectorService.FullWalkStart(Now)));
    }

    [Fact]
    public async Task Glooko_WithItsOwnOffset_IsStillListed()
    {
        var readers = await ReadersAsync(("glooko", "{\"timezoneOffset\":10}"));

        readers.Select(r => r.ConnectorId).Should().Equal("glooko");
    }

    [Fact]
    public async Task Tandem_WithNoZoneOrOffset_IsListedFromItsFirstSyncStart()
    {
        var readers = await ReadersAsync(("tandem", "{}"));

        readers.Should().ContainSingle().Which.Should().Be(
            new ConnectorTimelineReader("tandem", "Tandem Source", ConnectorRunLimits.InitialSyncFloor(Now)));
        readers[0].LeavesDataBefore.Should().Be(ConnectorRunLimits.InitialSyncFloor(Now));
    }

    [Theory]
    [InlineData("{\"timeZoneId\":\"Australia/Sydney\"}")]
    [InlineData("{\"timezoneOffset\":10}")]
    public async Task Tandem_WithItsOwnZoneOrOffset_IsNotListed(string stored)
    {
        var readers = await ReadersAsync(("tandem", stored));

        readers.Should().BeEmpty();
    }

    [Fact]
    public async Task Tandem_WithAnUnknownZoneAndNoOffset_IsListed()
    {
        var readers = await ReadersAsync(("tandem", "{\"timeZoneId\":\"Not/AZone\"}"));

        readers.Select(r => r.ConnectorId).Should().Equal("tandem");
    }

    [Fact]
    public async Task Tandem_WithAZoneSetForTheInstance_IsNotListed()
    {
        var readers = await ReadersAsync(
            new Dictionary<string, string?> { ["Connectors:Tandem:TimeZoneId"] = "Australia/Sydney" },
            ("tandem", "{}"));

        readers.Should().BeEmpty();
    }

    [Fact]
    public async Task MyFitnessPal_WithNoOffset_IsListedFromTheStartOfItsDiary()
    {
        var readers = await ReadersAsync(("myfitnesspal", "{}"));

        readers.Should().ContainSingle().Which.Should().Be(
            new ConnectorTimelineReader("myfitnesspal", "MyFitnessPal", MyFitnessPalConstants.DiaryStart));
        readers[0].LeavesDataBefore.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"timezoneOffset\":10}")]
    [InlineData("{\"enabled\":false}")]
    public async Task MyFitnessPal_WithItsOwnOffsetOrTurnedOff_IsNotListed(string stored)
    {
        var readers = await ReadersAsync(("myfitnesspal", stored));

        readers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("glooko")]
    [InlineData("tandem")]
    [InlineData("myfitnesspal")]
    public async Task AConnector_IsListedOnlyWithASupportedDataTypeTurnedOn(string connector)
    {
        var supported = ConnectorMetadataService.GetRegistrationByConnectorId(connector)!.SupportedDataTypes;

        (await ReadersAsync((connector, WithTypesOff(supported)))).Should().BeEmpty();
        foreach (var on in supported)
        {
            var readers = await ReadersAsync((connector, WithTypesOff(supported.Where(type => type != on))));
            readers.Select(r => r.ConnectorId).Should().Equal([connector], "{0} is on", on);
        }
    }

    [Fact]
    public async Task ATurnedOffConnector_IsNotListed()
    {
        var readers = await ReadersAsync(("glooko", "{\"enabled\":false}"), ("tandem", "{\"enabled\":false}"));

        readers.Should().BeEmpty();
    }

    [Fact]
    public async Task AConnectorWithNoStoredConfiguration_IsNotListed()
    {
        var readers = await ReadersAsync();

        readers.Should().BeEmpty();
    }

    [Fact]
    public async Task AConnectorThatDoesNotReadTheTimeline_IsNotListed()
    {
        var readers = await ReadersAsync(("nightscout", "{}"));

        readers.Should().BeEmpty();
    }

    [Fact]
    public async Task BothConnectorsAreListedTogether()
    {
        var readers = await ReadersAsync(("glooko", "{}"), ("tandem", "{}"));

        readers.Select(r => r.ConnectorId).Should().BeEquivalentTo("glooko", "tandem");
    }

    private static string WithTypesOff(IEnumerable<SyncDataType> types) =>
        JsonSerializer.Serialize(types.ToDictionary(type => $"sync{type}", _ => false));

    private static Task<IReadOnlyList<ConnectorTimelineReader>> ReadersAsync(
        params (string Connector, string Stored)[] stored) => ReadersAsync([], stored);

    private static async Task<IReadOnlyList<ConnectorTimelineReader>> ReadersAsync(
        Dictionary<string, string?> instanceSettings, params (string Connector, string Stored)[] stored)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using var context = db.CreateContext(TenantId);
        context.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        await context.SaveChangesAsync();
        var repository = new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System);
        foreach (var (connector, json) in stored)
            await repository.SaveConfigurationAsync(connector, json, null, null, CancellationToken.None);
        var instance = new ConfigurationBuilder().AddInMemoryCollection(instanceSettings).Build();
        var service = ConnectorHistoryReachTests.ConfigurationService(context, repository, instance);

        return await service.GetTimelineReadersAsync(Now);
    }
}
