using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A MyFitnessPal diary stored as UTC and re-imported once the tenant's zone is New York, four hours behind:
/// each stored entry moves on its own row, what a person decided about it stays, and nothing is added.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MyFitnessPalReimportStoredEntriesTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Noon = new(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NoonInNewYork = Noon.AddHours(4);

    private readonly NocturneDbContext _context = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"mfp-reimport-{Guid.NewGuid():N}").Options)
    { TenantId = TenantId };

    private readonly Mock<IMealMatchingService> _matching = new();

    public void Dispose() => _context.Dispose();

    private async Task<Guid> StoredAsync(
        string externalId, DateTimeOffset at, string mealName = "",
        ConnectorFoodEntryStatus status = ConnectorFoodEntryStatus.Pending, Guid? carbIntake = null)
    {
        var id = Guid.CreateVersion7();
        _context.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
        {
            Id = id,
            TenantId = TenantId,
            ConnectorSource = DataSources.MyFitnessPalConnector,
            ExternalEntryId = externalId,
            ConsumedAt = at,
            MealName = mealName,
            Carbs = 30,
            Status = status,
            MatchedCarbIntakeId = carbIntake,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    private Task<SyncResult> ReimportAsync(FakeHttpHandler source) =>
        SyncAsync(source, SyncRequest.Recorrection(
            new MyFitnessPalConnectorConfiguration().TimelineReadFrom(Now.UtcDateTime)!.Value, Now.UtcDateTime));

    private Task<SyncResult> ManualAsync(FakeHttpHandler source) =>
        SyncAsync(source, new SyncRequest { From = MyFitnessPalConstants.DiaryStart, To = Now.UtcDateTime });

    private async Task<SyncResult> SyncAsync(FakeHttpHandler source, SyncRequest request)
    {
        var clock = new FakeTimeProvider(Now);
        var entries = new ConnectorFoodEntryService(
            new ConnectorFoodEntryRepository(_context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, clock),
            _matching.Object, clock, NullLogger<ConnectorFoodEntryService>.Instance);
        var owner = new Mock<ITenantOwnerResolver>();
        owner.Setup(o => o.GetOwnerSubjectIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(PurifyingMetadataPublisher.Create(connectorFoodEntries: entries, tenantOwner: owner.Object));
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        var configuration = new Mock<IConnectorConfigurationService>();
        configuration.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        var profile = new Mock<ITherapySettingsResolver>();
        profile.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("America/New_York");
        var http = new HttpClient(source);
        var servers = new ConnectorServerResolver<MyFitnessPalConnectorConfiguration>(null, null, null);
        var tokens = new MyFitnessPalAuthTokenProvider(
            http, new ConnectorTokenCache(clock), servers, ResolvedTenant.Accessor(),
            NullLogger<MyFitnessPalAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), clock);
        var service = new MyFitnessPalConnectorService(
            http, servers, NullLogger<MyFitnessPalConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            tokens, configuration.Object, clock, publisher.Object, profile.Object);

        var config = new MyFitnessPalConnectorConfiguration { Username = "user@example.com", Password = "secret" };
        var result = await service.SyncDataAsync(request, config, CancellationToken.None);
        _context.ChangeTracker.Clear();
        return result;
    }

    private Task<List<ConnectorFoodEntryEntity>> RowsAsync() =>
        _context.ConnectorFoodEntries.AsNoTracking().OrderBy(e => e.ExternalEntryId).ToListAsync();

    [Fact]
    public async Task A_stored_entry_moves_on_its_own_row_and_nothing_is_added()
    {
        var timed = await StoredAsync("a-timed", Noon);
        var untimed = await StoredAsync("b-untimed", Noon.AddHours(6), "Dinner");

        var result = await ReimportAsync(MyFitnessPalDiary.Of(
            [new("a-timed", "2026-07-10", "12:00:00"), new("b-untimed", "2026-07-10")]));

        result.Success.Should().BeTrue();
        (await RowsAsync()).Select(e => (e.Id, e.ConsumedAt, e.MealName, e.Status)).Should().Equal(
            (timed, NoonInNewYork, "", ConnectorFoodEntryStatus.Pending),
            (untimed, NoonInNewYork.AddHours(6), "Dinner", ConnectorFoodEntryStatus.Pending));
        _matching.Verify(m => m.WithdrawSuggestionAsync("owner", timed, It.IsAny<CancellationToken>()), Times.Once);
        _matching.Verify(m => m.WithdrawSuggestionAsync("owner", untimed, It.IsAny<CancellationToken>()), Times.Once);
        _matching.Invocations.Should().HaveCount(2, "a corrected time raises no suggestion");
    }

    [Fact]
    public async Task An_entry_that_was_never_stored_is_not_added_and_no_suggestion_changes()
    {
        var kept = new DateTimeOffset(2026, 7, 10, 16, 0, 0, TimeSpan.Zero);
        await StoredAsync("stored", kept);

        var result = await ReimportAsync(MyFitnessPalDiary.Of(
            [new("stored", "2026-07-10", "12:00:00"), new("never-stored", "2023-02-01", "12:00:00")]));

        result.Success.Should().BeTrue();
        (await RowsAsync()).Select(e => (e.ExternalEntryId, e.ConsumedAt)).Should().Equal(("stored", kept));
        _matching.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_entry_stays_deleted_at_its_time_and_no_suggestion_changes()
    {
        await StoredAsync("deleted", Noon, status: ConnectorFoodEntryStatus.Deleted);

        var result = await ReimportAsync(MyFitnessPalDiary.Of([new("deleted", "2026-07-10", "12:00:00")]));

        result.Success.Should().BeTrue();
        (await RowsAsync()).Select(e => (e.ConsumedAt, e.Status)).Should().Equal((Noon, ConnectorFoodEntryStatus.Deleted));
        _matching.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_manual_sync_over_a_long_range_adds_an_old_entry_and_restores_a_deleted_one()
    {
        var deleted = await StoredAsync("deleted", Noon, status: ConnectorFoodEntryStatus.Deleted);

        await ManualAsync(MyFitnessPalDiary.Of(
            [new("deleted", "2026-07-10", "12:00:00"), new("never-stored", "2023-02-01", "12:00:00")]));

        var rows = await RowsAsync();
        rows.Select(e => (e.ExternalEntryId, e.ConsumedAt, e.Status)).Should().Equal(
            ("deleted", NoonInNewYork, ConnectorFoodEntryStatus.Pending),
            ("never-stored", new DateTimeOffset(2023, 2, 1, 17, 0, 0, TimeSpan.Zero), ConnectorFoodEntryStatus.Pending));
        _matching.Verify(m => m.ProcessNewFoodEntriesAsync(
            "owner", It.Is<IEnumerable<Guid>>(ids => ids.ToHashSet().SetEquals(rows.Select(r => r.Id))),
            It.IsAny<CancellationToken>()), Times.Once);
        rows[0].Id.Should().Be(deleted);
    }

    [Theory]
    [InlineData(ConnectorFoodEntryStatus.Matched)]
    [InlineData(ConnectorFoodEntryStatus.Standalone)]
    public async Task An_entry_a_person_accepted_or_dismissed_moves_and_keeps_that_decision(ConnectorFoodEntryStatus status)
    {
        var carbIntake = Guid.CreateVersion7();
        var foodLine = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity { Id = carbIntake, TenantId = TenantId, Timestamp = Noon.UtcDateTime, Carbs = 40 });
        _context.TreatmentFoods.Add(new TreatmentFoodEntity
        {
            Id = foodLine,
            TenantId = TenantId,
            CarbIntakeId = carbIntake,
            Carbs = 25,
            Portions = 2,
            TimeOffsetMinutes = 5,
        });
        Guid? matched = status == ConnectorFoodEntryStatus.Matched ? carbIntake : null;
        var entry = await StoredAsync("entry", Noon, status: status, carbIntake: matched);

        await ReimportAsync(MyFitnessPalDiary.Of([new("entry", "2026-07-10", "12:00:00")]));

        (await RowsAsync()).Select(e => (e.Id, e.ConsumedAt, e.Status, e.MatchedCarbIntakeId))
            .Should().Equal((entry, NoonInNewYork, status, matched));
        (await _context.CarbIntakes.AsNoTracking().ToListAsync()).Select(c => (c.Id, c.Timestamp, c.Carbs))
            .Should().Equal((carbIntake, Noon.UtcDateTime, 40d));
        (await _context.TreatmentFoods.AsNoTracking().ToListAsync())
            .Select(f => (f.Id, f.CarbIntakeId, f.Carbs, f.Portions, f.TimeOffsetMinutes))
            .Should().Equal((foodLine, carbIntake, 25m, 2m, 5));
    }

    /// <summary>The entry's corrected time, 12:00 UTC, is after the run, so the run does not store it.</summary>
    [Fact]
    public async Task An_entry_that_moves_out_of_the_window_is_left_as_it_is_and_not_withdrawn()
    {
        var stored = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero);
        await StoredAsync("entry", stored);

        var result = await ReimportAsync(MyFitnessPalDiary.Of([new("entry", "2026-07-20", "08:00:00")]));

        result.Success.Should().BeTrue();
        (await RowsAsync()).Select(e => (e.ConsumedAt, e.Status)).Should().Equal((stored, ConnectorFoodEntryStatus.Pending));
    }
}
