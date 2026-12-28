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

    private Task<SyncResult> ScheduledAsync(FakeHttpHandler source) =>
        SyncAsync(source, new SyncRequest { DataTypes = [SyncDataType.Food] });

    private static readonly DateTimeOffset InTheWindow = new(2026, 7, 18, 16, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The diary now has the entry on a day before the window of a scheduled run. The one with no time takes its
    /// hour from the meal the new day names, or else from the stored one.
    /// </summary>
    [Theory]
    [InlineData("12:00:00", null, 16, "Dinner")]
    [InlineData(null, null, 22, "Dinner")]
    [InlineData(null, "Breakfast", 12, "Breakfast")]
    public async Task An_entry_moved_to_a_day_before_the_window_goes_to_that_day_on_its_own_row(
        string? time, string? newMeal, int hour, string meal)
    {
        var moved = await StoredAsync("moved", InTheWindow, "Dinner");
        var source = MyFitnessPalDiary.Of([new("moved", "2026-07-05", time), new("never-stored", "2026-07-04", "12:00:00")]);
        if (newMeal is not null)
            source = source.NamingMeal("2026-07-05", newMeal);

        var result = await ScheduledAsync(source);

        result.Success.Should().BeTrue();
        (await RowsAsync()).Select(e => (e.Id, e.ConsumedAt, e.MealName, e.Status, e.Carbs)).Should().Equal(
            (moved, new DateTimeOffset(2026, 7, 5, hour, 0, 0, TimeSpan.Zero), meal, ConnectorFoodEntryStatus.Pending, 30m));
    }

    /// <summary>
    /// The diary now has the entry on another day of the window, with no time, and the meals of that day cannot be
    /// matched to it. A withdrawn entry goes to the day that it comes back on.
    /// </summary>
    [Theory]
    [InlineData("Dinner", ConnectorFoodEntryStatus.Pending, 22)]
    [InlineData("Dinner", ConnectorFoodEntryStatus.Deleted, 22)]
    [InlineData("Second breakfast", ConnectorFoodEntryStatus.Pending, 16)]
    [InlineData("", ConnectorFoodEntryStatus.Pending, 16)]
    public async Task An_untimed_entry_moved_to_another_day_of_the_window_goes_to_that_day_at_the_hour_of_its_stored_meal(
        string meal, ConnectorFoodEntryStatus status, int hour)
    {
        var moved = await StoredAsync("moved", InTheWindow, meal, status);

        await ScheduledAsync(MyFitnessPalDiary.Of([new("moved", "2026-07-16")]));

        (await RowsAsync()).Select(e => (e.Id, e.ConsumedAt, e.MealName, e.Status)).Should().Equal(
            (moved, new DateTimeOffset(2026, 7, 16, hour, 0, 0, TimeSpan.Zero), meal, ConnectorFoodEntryStatus.Pending));
        _matching.Verify(m => m.ProcessNewFoodEntriesAsync(
            "owner", It.Is<IEnumerable<Guid>>(ids => ids.SequenceEqual(new[] { moved })), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The first and the last time of 07-18 in New York, and one that is on 07-19 in UTC.</summary>
    [Theory]
    [InlineData("2026-07-18T04:00:00Z")]
    [InlineData("2026-07-18T23:30:00Z")]
    [InlineData("2026-07-19T03:59:59Z")]
    public async Task An_untimed_entry_whose_meal_is_not_found_keeps_its_time_on_the_same_local_day(string at)
    {
        var stored = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
        await StoredAsync("entry", stored, "Dinner");

        await ScheduledAsync(MyFitnessPalDiary.Of([new("entry", "2026-07-18")]));

        (await RowsAsync()).Select(e => (e.ConsumedAt, e.MealName)).Should().Equal((stored, "Dinner"));
        _matching.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_moved_to_a_day_after_the_range_of_a_manual_sync_goes_to_that_day()
    {
        await StoredAsync("moved", Noon);

        await SyncAsync(
            MyFitnessPalDiary.Of([new("moved", "2026-07-15", "12:00:00")]),
            new SyncRequest { From = Noon.UtcDateTime.AddDays(-1), To = Noon.UtcDateTime.AddDays(1) });

        (await RowsAsync()).Select(e => (e.ConsumedAt, e.Status)).Should().Equal(
            (new DateTimeOffset(2026, 7, 15, 16, 0, 0, TimeSpan.Zero), ConnectorFoodEntryStatus.Pending));
    }

    /// <summary>The first page holds the current copy, and the entry was read again from its old place.</summary>
    [Theory]
    [InlineData("2026-07-05", "2026-07-18", 5)]
    [InlineData("2026-07-18", "2026-07-05", 18)]
    public async Task An_entry_read_twice_goes_to_the_day_of_its_current_copy(string current, string old, int day)
    {
        await StoredAsync("moved", InTheWindow);

        await ScheduledAsync(MyFitnessPalDiary.OfPages(
            [[new("moved", current, "12:00:00")], [new("moved", old, "12:00:00")]]));

        (await RowsAsync()).Should().ContainSingle().Which.ConsumedAt.Day.Should().Be(day);
    }

    [Theory]
    [InlineData(ConnectorFoodEntryStatus.Matched)]
    [InlineData(ConnectorFoodEntryStatus.Standalone)]
    [InlineData(ConnectorFoodEntryStatus.Deleted)]
    public async Task An_entry_that_is_on_offer_no_more_stays_when_the_diary_moves_it_before_the_window(ConnectorFoodEntryStatus status)
    {
        await StoredAsync("moved", InTheWindow, status: status);

        await ScheduledAsync(MyFitnessPalDiary.Of([new("moved", "2026-07-05", "12:00:00")]));

        (await RowsAsync()).Select(e => (e.ConsumedAt, e.Status)).Should().Equal((InTheWindow, status));
    }

    [Fact]
    public async Task An_entry_stored_before_the_window_is_not_touched()
    {
        var old = new DateTimeOffset(2026, 7, 5, 9, 0, 0, TimeSpan.Zero);
        await StoredAsync("old", old);

        await ScheduledAsync(MyFitnessPalDiary.Of([new("old", "2026-07-05", "12:00:00")]));

        (await RowsAsync()).Should().ContainSingle().Which.ConsumedAt.Should().Be(old);
        _matching.Invocations.Should().BeEmpty();
    }

    /// <summary>
    /// The window of a scheduled run ends at 06:00 on 07-21 in New York, before the hour of any meal. The next run
    /// finds the entry on its day and leaves it there.
    /// </summary>
    [Theory]
    [InlineData(null, "Lunch", ConnectorFoodEntryStatus.Pending, 16)]
    [InlineData(null, "", ConnectorFoodEntryStatus.Pending, 16)]
    [InlineData("Breakfast", "Dinner", ConnectorFoodEntryStatus.Pending, 12)]
    [InlineData("Breakfast", "Dinner", ConnectorFoodEntryStatus.Deleted, 12)]
    [InlineData("Breakfast", "Dinner", ConnectorFoodEntryStatus.Matched, 12)]
    [InlineData("Breakfast", "Dinner", ConnectorFoodEntryStatus.Standalone, 12)]
    public async Task An_untimed_entry_moved_to_the_last_day_goes_there_though_its_meal_hour_is_after_the_window(
        string? newMeal, string storedMeal, ConnectorFoodEntryStatus status, int hour)
    {
        var moved = await StoredAsync("moved", InTheWindow, storedMeal, status);

        for (var run = 1; run <= 2; run++)
        {
            var source = MyFitnessPalDiary.Of([new("moved", "2026-07-21")]);
            if (newMeal is not null)
                source = source.NamingMeal("2026-07-21", newMeal);

            await ScheduledAsync(source);

            (await RowsAsync()).Select(e => (e.Id, e.ConsumedAt, e.MealName, e.Status)).Should().Equal(
                [(moved, new DateTimeOffset(2026, 7, 21, hour, 0, 0, TimeSpan.Zero), newMeal ?? storedMeal,
                    status == ConnectorFoodEntryStatus.Deleted ? ConnectorFoodEntryStatus.Pending : status)], "of run {0}", run);
        }
    }

    private static readonly SyncRequest FromTenOnTheSixth = new()
    {
        From = new DateTime(2026, 7, 6, 14, 0, 0, DateTimeKind.Utc),
        To = new DateTime(2026, 7, 8, 14, 0, 0, DateTimeKind.Utc),
    };

    private static SyncRequest Request(bool recorrection) => recorrection
        ? SyncRequest.Recorrection(FromTenOnTheSixth.From!.Value, FromTenOnTheSixth.To!.Value)
        : FromTenOnTheSixth;

    [Theory]
    [InlineData("Breakfast", null, false)]
    [InlineData("Dinner", "Breakfast", false)]
    [InlineData("Breakfast", null, true)]
    [InlineData("Dinner", "Breakfast", true)]
    public async Task An_untimed_entry_moved_to_the_first_day_goes_there_though_its_meal_hour_is_before_the_window(
        string storedMeal, string? newMeal, bool recorrection)
    {
        await StoredAsync("moved", InTheWindow, storedMeal);
        var source = MyFitnessPalDiary.Of([new("moved", "2026-07-06")]);
        if (newMeal is not null)
            source = source.NamingMeal("2026-07-06", newMeal);

        await SyncAsync(source, Request(recorrection));

        (await RowsAsync()).Select(e => (e.ConsumedAt, e.MealName)).Should().Equal(
            (new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero), "Breakfast"));
    }

    /// <summary>One entry stays on the first day, one has a time, two were never stored, and one moved to a day before the window.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Any_other_entry_whose_time_is_outside_the_window_is_left_as_it_is(bool recorrection)
    {
        var sameDay = new DateTimeOffset(2026, 7, 6, 23, 30, 0, TimeSpan.Zero);
        await StoredAsync("a-same-day", sameDay, "Dinner");
        await StoredAsync("b-timed", InTheWindow, "Dinner");
        await StoredAsync("e-before", InTheWindow, "Dinner");
        var source = MyFitnessPalDiary.Of(
            [new("a-same-day", "2026-07-06"), new("b-timed", "2026-07-08", "11:00:00"), new("c-new", "2026-07-08", "11:00:00"),
             new("d-new", "2026-07-08"), new("e-before", "2026-07-01")])
            .NamingMeal("2026-07-06", "Breakfast");

        await SyncAsync(source, Request(recorrection));

        (await RowsAsync()).Select(e => (e.ExternalEntryId, e.ConsumedAt, e.MealName)).Should().Equal(
            ("a-same-day", sameDay, "Dinner"), ("b-timed", InTheWindow, "Dinner"), ("e-before", InTheWindow, "Dinner"));
        _matching.Invocations.Should().BeEmpty();
    }

    /// <summary>07-21 begins before a scheduled run's end, 06:00 on that day in New York, and noon is after it.</summary>
    [Fact]
    public async Task An_untimed_entry_moved_from_the_range_of_a_manual_sync_to_tomorrow_goes_there()
    {
        await StoredAsync("moved", Noon, "Lunch");

        await SyncAsync(
            MyFitnessPalDiary.Of([new("moved", "2026-07-21")]),
            new SyncRequest { From = Noon.UtcDateTime.AddDays(-1), To = Noon.UtcDateTime.AddDays(1) });

        (await RowsAsync()).Select(e => (e.ConsumedAt, e.Status)).Should().Equal(
            (new DateTimeOffset(2026, 7, 21, 16, 0, 0, TimeSpan.Zero), ConnectorFoodEntryStatus.Pending));
    }
}
