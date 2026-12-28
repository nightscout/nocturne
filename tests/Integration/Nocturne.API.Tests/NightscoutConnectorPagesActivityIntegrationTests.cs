using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The Nightscout connector reading heart rates and steps from another Nocturne: it pages the v1
/// activity endpoint on the <c>created_at</c> each record is served with, so that field and the
/// endpoint's <c>find[created_at]</c> have to name the same time.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class NightscoutConnectorPagesActivityIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int PageSize = 10;

    private const string SourceSecret = "nightscout-source-secret";

    private static readonly DateTime Newest = new(2026, 3, 1, 11, 0, 0, 250, DateTimeKind.Utc);

    [Fact]
    public async Task Heart_rates_and_steps_over_several_pages_are_each_published_once_with_their_own_time()
    {
        // A page of heart rates and steps in turn, a millisecond that two pages share, one that
        // holds more than a page, and older records below it.
        var stored = new Dictionary<string, string>();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            for (var minute = 0; minute < 8; minute++)
                Add(minute % 2 == 0, Newest.AddMinutes(-minute));
            for (var i = 0; i < 6; i++)
                Add(i % 2 == 0, Newest.AddMinutes(-20));
            for (var i = 0; i < 24; i++)
                Add(i % 2 == 0, Newest.AddMinutes(-40));
            for (var minute = 60; minute < 75; minute++)
                Add(minute % 2 == 0, Newest.AddMinutes(-minute));
            await db.SaveChangesAsync();

            void Add(bool heartRate, DateTime at)
            {
                var id = MongoObjectId.NewObjectId();
                stored.Add(id, at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                if (heartRate)
                    db.HeartRates.Add(new HeartRateEntity { Id = Guid.CreateVersion7(), OriginalId = id, Timestamp = at, Bpm = 70 });
                else
                    db.StepCounts.Add(new StepCountEntity { Id = Guid.CreateVersion7(), OriginalId = id, Timestamp = at, Metric = 12 });
            }
        }

        // The connector sends the hash of its secret, not the secret.
        await using (var conn = await OpenPostgresAsync())
            await AuthTestHelpers.SeedApiSecretGrantAsync(
                conn, Fixture.TenantId, Fixture.OwnerSubjectId, HashUtils.Sha1Hex(SourceSecret));

        var (result, pages) = await SyncActivityAsync();

        result.Success.Should().BeTrue(string.Join("; ", [result.Message, .. result.Errors]));
        pages.Should().HaveCountGreaterThan(4, "{0} records do not fit a few pages of {1}", stored.Count, PageSize);
        pages.SelectMany(p => p).Should().BeEquivalentTo(stored.Select(s => (s.Key, s.Value)));
    }

    private async Task<(SyncResult Result, List<(string Id, string CreatedAt)[]> Pages)> SyncActivityAsync()
    {
        var pages = new List<(string, string)[]>();
        var metadata = new Mock<IMetadataPublisher>();
        metadata
            .Setup(p => p.PublishActivityAsync(
                It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Activity>, string, WriteOrigin, CancellationToken>(
                (page, _, _, _) => pages.Add([.. page.Select(a => (a.Id!, a.CreatedAt!))]))
            .ReturnsAsync(true);
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(metadata.Object);

        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        using var source = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var connector = new NightscoutConnectorService(
            source,
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        var result = await connector.SyncDataAsync(
            new SyncRequest { From = Newest.AddHours(-6), To = Newest.AddHours(1), DataTypes = [SyncDataType.Activity] },
            new NightscoutConnectorConfiguration
            {
                Url = Fixture.ApiBaseUrl,
                ApiSecret = SourceSecret,
                MaxCount = PageSize,
            },
            CancellationToken.None);
        return (result, pages);
    }
}
