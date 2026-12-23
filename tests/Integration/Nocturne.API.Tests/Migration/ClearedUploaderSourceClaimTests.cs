using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// An imported span held under its uploader's name, as an older build stored it, is claimed by the Nightscout
/// connector's next publish of it once <see cref="ClearUploaderNameSourceOnImportedStateSpans"/> has run, and a
/// treatment's then follows the edits and deletes of recent pulls. Before, a publish writes its times but leaves it under the uploader.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class ClearedUploaderSourceClaimTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Uploader = "xDrip";
    private const string Connector = DataSources.NightscoutConnector;

    private readonly string _id = MongoObjectId.NewObjectId();
    private readonly long _at = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds();

    public static TheoryData<string, bool> TreatmentSpans => new()
    {
        { "Temporary Target", true },
        { "Temporary Target", false },
        { "Temporary Override", true },
        { "Temporary Override", false },
    };

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:cleared-uploader-source");

    private Treatment Span(string eventType, double duration, string? source) => new()
    {
        Id = _id,
        EventType = eventType,
        Mills = _at,
        DurationOnWire = duration,
        TargetTop = 120,
        TargetBottom = 100,
        EnteredBy = Uploader,
        DataSource = source,
    };

    private async Task<StateSpanEntity> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.StateSpans.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(s => s.TenantId == Fixture.TenantId && s.LegacyId == _id);
    }

    private async Task HoldUnderTheUploaderAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.Where(s => s.LegacyId == _id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Source, Uploader)))
            .Should().Be(1);
    }

    private async Task RunThePassAsync()
    {
        await using var conn = new NpgsqlConnection(Fixture.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(ClearUploaderNameSourceOnImportedStateSpans.ClearSql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [Theory]
    [MemberData(nameof(TreatmentSpans))]
    public async Task ATreatmentsSpan_FollowsUpstreamEditsAndDeletes_OnlyOnceItsSourceIsCleared(string eventType, bool cleared)
    {
        await using (var scope = OpenTenantScope())
            await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
                .CreateTreatmentsAsync([Span(eventType, 30, source: null)], WriteOrigin.Backfill);
        await HoldUnderTheUploaderAsync();
        if (cleared)
            await RunThePassAsync();

        await using (var scope = OpenTenantScope())
        using (NightscoutPull.Begin())
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishTreatmentsAsync([Span(eventType, 45, Connector)], Connector, WriteOrigin.Live)).Should().BeTrue();

        (await StoredAsync()).Source.Should().Be(cleared ? Connector : Uploader);

        await using (var scope = OpenTenantScope())
        using (NightscoutPull.Begin())
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishRecentTreatmentsAsync([Span(eventType, 60, Connector)], Connector, WriteOrigin.Live)).Should().Be(cleared ? 1 : 0);

        int deleted;
        await using (var scope = OpenTenantScope())
        using (NightscoutPull.Begin())
            deleted = await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .DeleteTreatmentsAsync(Connector, new HashSet<string> { _id });

        var stored = await StoredAsync();
        deleted.Should().Be(cleared ? 1 : 0);
        (stored.DeletedAt is not null).Should().Be(cleared);
        (stored.EndTimestamp - stored.StartTimestamp).Should().Be(TimeSpan.FromMinutes(cleared ? 60 : 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnActivitysSpan_IsClaimedByTheConnector_OnlyOnceItsSourceIsCleared_AndServesTheSameEnteredBy(bool cleared)
    {
        Activity Exercise(string? source) => new()
        {
            Id = _id,
            Type = "Running",
            Mills = _at,
            Duration = 30,
            EnteredBy = Uploader,
            DataSource = source,
        };
        await using (var scope = OpenTenantScope())
            await scope.ServiceProvider.GetRequiredService<IActivityService>()
                .CreateActivitiesAsync([Exercise(source: null)], WriteOrigin.Backfill);
        await HoldUnderTheUploaderAsync();
        if (cleared)
            await RunThePassAsync();

        await using (var scope = OpenTenantScope())
            (await scope.ServiceProvider.GetRequiredService<IActivityService>().GetStoredActivitiesAsync(_id))
                .Should().ContainSingle().Which.EnteredBy.Should().Be(Uploader);

        await using (var scope = OpenTenantScope())
        using (NightscoutPull.Begin())
            await scope.ServiceProvider.GetRequiredService<IActivityService>()
                .CreateActivitiesAsync([Exercise(Connector)], WriteOrigin.Live);

        (await StoredAsync()).Source.Should().Be(cleared ? Connector : Uploader);
    }
}
