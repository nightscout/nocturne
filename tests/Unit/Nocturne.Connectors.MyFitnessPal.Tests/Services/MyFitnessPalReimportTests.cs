using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Mappers;
using Nocturne.Connectors.MyFitnessPal.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>
/// A re-import after a time zone change reads the whole diary and sends only the entries already stored. It
/// takes the hour of an entry with no time from its stored meal name, and does not say it finished when it
/// stopped before it reached every stored entry. Any other run says so when it stopped before it covered its range.
/// </summary>
public class MyFitnessPalReimportTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);

    private readonly List<ConnectorFoodEntryImport> _imported = [];
    private readonly Mock<IMetadataPublisher> _store = new();
    private readonly InMemoryUnreadRecordKeeper _unread = new();
    private readonly Dictionary<string, string> _stored = [];
    private readonly Dictionary<string, DateTimeOffset> _storedAt = [];
    private readonly InMemoryConnectorStateStore _state = new();
    private IReadOnlyList<ConnectorFoodEntry>? _publishAnswer = [];

    public MyFitnessPalReimportTests()
    {
        _store.Setup(p => p.PublishConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<ConnectorFoodEntryImport> batch, string _, WriteOrigin _, CancellationToken _) => _imported.AddRange(batch))
            .ReturnsAsync(() => _publishAnswer);
        _store.Setup(p => p.GetStoredFoodEntriesAsync(DataSources.MyFitnessPalConnector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _stored.ToDictionary(
                e => e.Key, e => new StoredFoodEntry(e.Value, _storedAt.GetValueOrDefault(e.Key, Now.AddDays(-2)))));
        _store.Setup(p => p.GetFoodEntriesByIdAsync(
                It.IsAny<IReadOnlyCollection<string>>(), DataSources.MyFitnessPalConnector, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) =>
                [.. _stored.Where(e => ids.Contains(e.Key)).Select(e => new ConnectorFoodEntry
                {
                    ExternalEntryId = e.Key, MealName = e.Value, ConsumedAt = _storedAt.GetValueOrDefault(e.Key, Now.AddDays(-2)),
                })]);
        _store.Setup(p => p.FindMissingConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> present, DateTimeOffset _, DateTimeOffset _, string _, CancellationToken _) =>
                [.. _stored.Keys.Except(present)]);
        _store.Setup(p => p.ReconcileConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
    }

    private MyFitnessPalClockTests.Fixture Fixture(FakeHttpHandler source, bool available = true)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(available);
        publisher.Setup(p => p.Metadata).Returns(_store.Object);
        publisher.Setup(p => p.State).Returns(_state);
        publisher.Setup(p => p.Unread).Returns(_unread);
        return new(new FakeTimeProvider(Now), [], publisher.Object, source);
    }

    private Task<SyncResult> ReimportAsync(FakeHttpHandler source, DateTimeOffset? from = null)
    {
        var fixture = Fixture(source);
        return fixture.Service.SyncDataAsync(
            SyncRequest.Recorrection(from?.UtcDateTime ?? MyFitnessPalConstants.DiaryStart, Now.UtcDateTime),
            fixture.Config, CancellationToken.None);
    }

    private Task<SyncResult> ScheduledAsync(FakeHttpHandler source)
    {
        var fixture = Fixture(source);
        return fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);
    }

    private void Stored(params string[] ids)
    {
        foreach (var id in ids)
            _stored[id] = "";
    }

    private void StoredReadsShouldBe(Times times) =>
        _store.Verify(p => p.GetStoredFoodEntriesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    private void WithdrawalsShouldBe(Times times) =>
        _store.Verify(p => p.ReconcileConnectorFoodEntriesAsync(
            It.IsAny<IEnumerable<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), times);

    private static MyFitnessPalDiaryEntry Entry(string id, string? lastModifiedAt = null, bool deleted = false) =>
        new(id, "2026-07-18", "12:00:00", lastModifiedAt, deleted);

    private static IReadOnlyList<MyFitnessPalDiaryEntry>[] Pages(int count, params MyFitnessPalDiaryEntry[] last) =>
        [.. Enumerable.Range(1, count).Select(i => (IReadOnlyList<MyFitnessPalDiaryEntry>)(i == count && last.Length > 0 ? last : [Entry($"e{i}")]))];

    private static IReadOnlyList<MyFitnessPalDiaryEntry>[] PagesBeforeTheWindow(int count) =>
        [.. Enumerable.Range(1, count).Select(i => (IReadOnlyList<MyFitnessPalDiaryEntry>)[new($"old{i}", "2023-02-01", "12:00:00")])];

    private void ShouldBeCutShort(SyncResult result, int stored)
    {
        (result.Success, result.Reason, result.UnreadBefore).Should().Be((false, ConnectorSyncReason.SyncCutShort, null));
        result.Errors.Should().Equal("The diary read stopped before it covered the requested range");
        ShouldHaveStoredAndWithdrawnNothing(result, stored);
    }

    private void ShouldBeCovered(SyncResult result, int stored)
    {
        (result.Success, result.Reason).Should().Be((true, null));
        ShouldHaveStoredAndWithdrawnNothing(result, stored);
    }

    private void ShouldHaveStoredAndWithdrawnNothing(SyncResult result, int stored)
    {
        _imported.Should().HaveCount(stored);
        result.ItemsSynced[SyncDataType.Food].Should().Be(stored);
        WithdrawalsShouldBe(Times.Never());
    }

    [Fact]
    public void Its_times_are_read_in_the_tenants_zone_from_the_start_of_the_diary_only_with_no_offset_of_its_own()
    {
        new MyFitnessPalConnectorConfiguration().TimelineReadFrom(Now.UtcDateTime).Should().Be(MyFitnessPalConstants.DiaryStart);
        new MyFitnessPalConnectorConfiguration { TimezoneOffset = 10 }.TimelineReadFrom(Now.UtcDateTime).Should().BeNull();
    }

    [Fact]
    public void A_name_from_MyFitnessPal_wins_over_the_stored_one()
    {
        var import = new MyFitnessPalFoodEntryMapper(NullLogger.Instance).Map(
            [new MfpFoodDiaryEntryNode { Id = "entry", Date = "2026-07-10", ConsumedNutrientSet = new() { Carbs = 30 } }],
            new MyFitnessPalClock(0, new TenantZone(null, null)),
            DateTimeOffset.UnixEpoch, Now,
            new Dictionary<string, string> { ["entry"] = "Breakfast" },
            new Dictionary<string, string> { ["entry"] = "Dinner" }).Single();

        (import.ConsumedAt.Hour, import.MealName, import.StoredMealName).Should().Be((8, "Breakfast", null));
    }

    [Fact]
    public async Task An_entry_with_no_time_takes_its_hour_from_its_stored_name_which_is_not_sent_as_a_new_name()
    {
        _stored["old"] = "Dinner";

        var result = await ReimportAsync(MyFitnessPalDiary.Of([new("old", "2026-07-10")]));

        result.Success.Should().BeTrue();
        var import = _imported.Should().ContainSingle().Which;
        import.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 10, 18, 0, 0, TimeSpan.Zero));
        import.IsTimeInferred.Should().BeTrue();
        import.StoredMealName.Should().Be("Dinner");
        import.MealName.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_name_is_used_only_for_an_entry_with_neither_a_time_nor_a_name_from_MyFitnessPal()
    {
        foreach (var id in (string[])["named", "timed", "instant", "neither"])
            _stored[id] = "Dinner";
        Stored("unnamed");
        var source = MyFitnessPalDiary.Of(
                [new("named", "2026-07-18"), new("timed", "2026-07-17", "09:13:00"), new("instant", "2026-07-16", "2026-07-16T09:13:00Z"),
                 new("neither", "2026-07-15"), new("unnamed", "2026-07-14")])
            .NamingMeal("2026-07-18", "Breakfast");

        await ReimportAsync(source);

        _imported.Select(e => (e.ExternalEntryId, e.ConsumedAt.UtcDateTime.TimeOfDay, e.MealName, e.StoredMealName)).Should().Equal(
            ("named", new TimeSpan(8, 0, 0), "Breakfast", null),
            ("timed", new TimeSpan(9, 13, 0), null, null),
            ("instant", new TimeSpan(9, 13, 0), null, null),
            ("neither", new TimeSpan(18, 0, 0), null, "Dinner"),
            ("unnamed", new TimeSpan(12, 0, 0), null, ""));
    }

    [Fact]
    public async Task Only_the_entries_already_stored_are_sent()
    {
        Stored("stored");

        var result = await ReimportAsync(MyFitnessPalDiary.Of([Entry("new"), Entry("stored"), new("old", "2023-02-01", "12:00:00")]));

        result.Success.Should().BeTrue();
        _imported.Select(e => e.ExternalEntryId).Should().Equal("stored");
    }

    [Fact]
    public async Task A_stored_entry_that_now_has_no_carbs_value_is_sent_with_unknown_carbs()
    {
        Stored("no-carbs", "stored");

        var result = await ReimportAsync(MyFitnessPalDiary.Of(
            [Entry("no-carbs") with { Carbs = false }, Entry("stored"), Entry("new") with { Carbs = false }]));

        result.Success.Should().BeTrue();
        result.ItemsUnreadable.Should().Be(0);
        _imported.Select(e => (e.ExternalEntryId, e.Carbs)).Should().Equal(("no-carbs", null), ("stored", 30m));
    }

    private static MyFitnessPalDiaryEntry Undated(string id) => new(id, "someday");

    [Fact]
    public async Task A_stored_entry_with_no_usable_date_stands_until_a_sync_reads_one_or_the_source_no_longer_has_it()
    {
        Stored("fixed", "deleted", "gone", "same");
        await ReimportAsync(MyFitnessPalDiary.Of([Undated("fixed"), Undated("deleted"), Undated("gone"), Undated("same")]));
        _unread.Standing.Keys.Should().BeEquivalentTo("entry:fixed", "entry:deleted", "entry:gone", "entry:same");

        await ScheduledAsync(MyFitnessPalDiary.Of([Entry("fixed"), Entry("deleted", deleted: true), Undated("same")]));

        _unread.Standing.Keys.Should().Equal("entry:same");
    }

    /// <summary>A run sends a stored one to its new day although that is before the window, and passes a new one over.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_with_no_usable_date_that_got_a_date_before_the_window_does_not_stand(bool isStored)
    {
        if (isStored)
            Stored("moved");
        await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(new("moved", "someday"), Entry("other")));
        _unread.Standing.Keys.Should().Equal("undated:moved");

        await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(new("moved", "2025-01-10", "12:00:00"), Entry("other")));

        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_entry_with_no_carbs_value_that_is_corrected_and_moved_before_the_window_does_not_stand()
    {
        Stored("moved");
        await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(Entry("moved") with { Carbs = false }, Entry("other")));
        _unread.Standing.Keys.Should().Equal("entry:moved");

        await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(new("moved", "2025-01-10", "12:00:00"), Entry("other")));

        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_read_once_with_a_date_and_once_without_is_not_reported()
    {
        await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(Entry("twice"), new("twice", "someday")));

        _imported.Select(e => e.ExternalEntryId).Should().Equal("twice");
        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_diary_left_out_stands_until_a_read_of_it_all_finds_every_entry_with_an_id()
    {
        const string noId = """{"node":{"date":"2026-07-18"}}""";
        const string undated = """{"node":{"id":"x","date":"someday"}}""";
        static FakeHttpHandler Diary(params string[] edges) => Page("false", edges);
        static FakeHttpHandler Page(string hasPrevious, params string[] edges) => MyFitnessPalDiary.Answering(
            """{"data":{"batchSync":{"foodDiaryEntries":{"edges":[EDGES],"pageInfo":{"hasPreviousPage":MORE}}}}}"""
                .Replace("MORE", hasPrevious).Replace("EDGES", string.Join(',', [.. edges, """{"node":{"id":"kept","date":"2026-07-18","consumedNutrientSet":{"totalCarbohydrates":30}}}"""])));
        Stored("x");

        (await ReimportAsync(Diary(noId, undated))).ItemsUnreadable.Should().Be(2);
        _unread.Standing.Keys.Should().BeEquivalentTo("entry-without-id:1", "entry:x");

        _state.Resume.Clear();
        await ScheduledAsync(Diary(noId));
        _unread.Standing.Should().HaveCount(2, "the entry with no id can be the one that is missing");

        _state.Resume.Clear();
        await ScheduledAsync(Page("null"));
        _unread.Standing.Should().HaveCount(2, "the read did not reach the end of the diary");

        _state.Resume.Clear();
        await ScheduledAsync(Diary());
        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_left_out_for_its_date_does_not_stand_once_a_sync_moves_it_to_a_day_outside_the_window()
    {
        Stored("moved");
        await ReimportAsync(MyFitnessPalDiary.Of(Undated("moved")));
        _unread.Standing.Keys.Should().Equal("entry:moved");

        await ScheduledAsync(MyFitnessPalDiary.Of(Entry("moved") with { Date = "2024-07-18" }));

        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_with_no_carbs_value_is_stored_and_leaves_no_note()
    {
        (await ScheduledAsync(MyFitnessPalDiary.Of(Entry("no-carbs") with { Carbs = false }))).ItemsUnreadable.Should().Be(0);

        _imported.Should().ContainSingle().Which.Carbs.Should().BeNull();
        _unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task A_manual_sync_over_a_long_range_sends_entries_that_are_not_stored()
    {
        var fixture = Fixture(MyFitnessPalDiary.Of([Entry("new"), new("old", "2023-02-01", "12:00:00")]));

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = MyFitnessPalConstants.DiaryStart, To = Now.UtcDateTime }, fixture.Config, CancellationToken.None);

        _imported.Select(e => e.ExternalEntryId).Should().Equal("new", "old");
        StoredReadsShouldBe(Times.Never());
    }

    [Theory]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[null]}""")]
    [InlineData("""{"items":[null,{"type":"diary_meal","diary_meal":"Dinner","nutritional_contents":{"energy":{"unit":"calories","value":100},"protein":5}}]}""")]
    [InlineData("null")]
    [InlineData("""{"items":[{"type":"diary_meal","diary_meal":"Dinner","nutritional_contents":{"energy":{"unit":"calories","value":900},"protein":5}}]}""")]
    public async Task A_day_whose_meals_cannot_be_read_or_do_not_add_up_costs_that_day_its_meal_names_only(string answer)
    {
        var source = MyFitnessPalDiary.Of([new("good", "2026-07-17"), new("bad", "2026-07-18")])
            .NamingMeal("2026-07-17", "Breakfast")
            .On("/v2/diary?entry_date=2026-07-18", _ => FakeHttpHandler.Json(answer));

        var result = await ScheduledAsync(source);

        result.Success.Should().BeTrue();
        source.CallsTo("entry_date=2026-07-18").Should().Be(1);
        _imported.Select(e => (e.ExternalEntryId, e.MealName)).Should().Equal(("good", "Breakfast"), ("bad", null));
    }

    [Fact]
    public async Task A_diary_page_with_no_list_of_entries_fails_the_run_and_withdraws_nothing()
    {
        Stored("stored");
        var source = MyFitnessPalDiary.Answering(
            """{"data":{"batchSync":{"foodDiaryEntries":{"edges":null,"pageInfo":{"hasPreviousPage":false} } } } }""");

        var result = await ScheduledAsync(source);

        (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.FetchFailed));
        WithdrawalsShouldBe(Times.Never());
    }

    [Fact]
    public async Task A_diary_page_that_comes_with_an_error_fails_the_run_and_withdraws_nothing()
    {
        Stored("left-out");
        var source = MyFitnessPalDiary.Answering(
            """
            {"errors":[{"message":"timeout"}],"data":{"batchSync":{"foodDiaryEntries":{"edges":[{
              "node":{"__typename":"ActiveFoodDiaryEntry","id":"given","date":"2026-07-18","consumedAt":"12:00:00",
                "quantity":1,"consumedNutrientSet":{"totalCarbohydrates":30}}}],"pageInfo":{"hasPreviousPage":false}}}}}
            """);

        var result = await ScheduledAsync(source);

        (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.FetchFailed));
        _imported.Should().BeEmpty();
        WithdrawalsShouldBe(Times.Never());
    }

    [Fact]
    public async Task A_run_that_read_the_whole_diary_and_could_not_store_it_withdraws_nothing_and_walks_again()
    {
        Stored("not-in-the-diary");
        _publishAnswer = null;

        await ScheduledAsync(MyFitnessPalDiary.Of(Entry("only")));

        WithdrawalsShouldBe(Times.Never());
        _state.Resume.Should().NotContainKey(MyFitnessPalConstants.FullWalkStamp);
    }

    [Fact]
    public async Task A_scheduled_run_asks_only_for_untimed_entries_with_no_name_or_an_hour_outside_the_window_and_uses_the_name_on_another_day()
    {
        foreach (var id in (string[])["moved", "same-day", "named", "timed", "named-after-the-window"])
            _stored[id] = "Dinner";
        _storedAt["moved"] = Now.AddDays(-4);
        var source = MyFitnessPalDiary.Of(
                [new("moved", "2026-07-18"), new("same-day", "2026-07-18"), new("named", "2026-07-17"), new("timed", "2026-07-16", "09:13:00"),
                 new("before-the-window", "2026-07-01"), new("named-after-the-window", "2026-07-21")])
            .NamingMeal("2026-07-17", "Breakfast")
            .NamingMeal("2026-07-21", "Lunch");

        await ScheduledAsync(source);

        StoredReadsShouldBe(Times.Never());
        _store.Verify(p => p.GetFoodEntriesByIdAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.ToHashSet().SetEquals(new[] { "moved", "same-day", "named-after-the-window" })),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _imported.Select(e => (e.ExternalEntryId, e.ConsumedAt.Hour, e.MealName, e.StoredMealName)).Should().Equal(
            ("moved", 18, null, "Dinner"), ("same-day", 12, null, null), ("named", 8, "Breakfast", null), ("timed", 9, null, null),
            ("named-after-the-window", 12, "Lunch", null));
    }

    [Fact]
    public async Task Stored_entries_that_cannot_be_read_fail_the_run_before_anything_is_stored()
    {
        _store.Setup(p => p.GetStoredFoodEntriesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        await this.Invoking(t => t.ReimportAsync(MyFitnessPalDiary.Of([new("old", "2026-07-10")])))
            .Should().ThrowAsync<TimeoutException>();

        _imported.Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_publisher_to_ask_nothing_is_sent_and_the_reimport_fails()
    {
        Stored("old");
        var fixture = Fixture(MyFitnessPalDiary.Of([new("old", "2026-07-10")]), available: false);

        var result = await fixture.Service.SyncDataAsync(
            SyncRequest.Recorrection(MyFitnessPalConstants.DiaryStart, Now.UtcDateTime), fixture.Config, CancellationToken.None);

        StoredReadsShouldBe(Times.Never());
        _imported.Should().BeEmpty();
        result.ItemsSynced[SyncDataType.Food].Should().Be(0);
        (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.PublishFailed));
    }

    [Fact]
    public async Task Stopping_at_the_page_limit_before_every_stored_entry_moves_what_was_read_and_says_how_far_it_got()
    {
        Stored("e1", "recent", "newer", "unreadable", "not-reached");
        var source = MyFitnessPalDiary.WithMoreAfter(Pages(
            MyFitnessPalConstants.MaxPagesPerSync,
            Entry("recent", "2025-06-01T00:00:00Z"),
            Entry("gone", "2025-03-04T15:06:00+10:00", deleted: true),
            Entry("newer", "2025-05-01T00:00:00Z"),
            Entry("unreadable", "long ago")));

        var result = await ReimportAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        _imported.Select(e => e.ExternalEntryId).Should().Equal("e1", "recent", "newer", "unreadable");
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.ReimportCutShort);
        result.UnreadBefore.Should().Be(new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero));
        result.UnreadBefore!.Value.Offset.Should().Be(TimeSpan.Zero);
        result.Errors.Should().Equal("The re-import did not reach every stored entry");
        WithdrawalsShouldBe(Times.Never());
    }

    [Fact]
    public async Task Stopping_at_the_page_limit_with_no_readable_date_gives_none()
    {
        Stored("not-reached");

        var result = await ReimportAsync(MyFitnessPalDiary.WithMoreAfter(Pages(
            MyFitnessPalConstants.MaxPagesPerSync, Entry("blank"), Entry("unreadable", "long ago"), Entry("silent") with { SyncInfo = false })));

        result.Reason.Should().Be(ConnectorSyncReason.ReimportCutShort);
        result.UnreadBefore.Should().BeNull();
    }

    [Fact]
    public async Task Stopping_at_the_page_limit_after_every_stored_entry_is_a_finished_reimport()
    {
        Stored("e1", "last");

        var result = await ReimportAsync(MyFitnessPalDiary.WithMoreAfter(
            Pages(MyFitnessPalConstants.MaxPagesPerSync, Entry("last", "2025-03-04T05:06:00Z"))));

        _imported.Select(e => e.ExternalEntryId).Should().Equal("e1", "last");
        (result.Success, result.Reason, result.UnreadBefore).Should().Be((true, null, null));
        WithdrawalsShouldBe(Times.Never());
    }

    /// <summary>Reading further back would move neither, so neither is an entry the re-import did not reach.</summary>
    [Fact]
    public async Task A_stored_entry_reported_as_deleted_or_with_no_usable_date_counts_as_reached()
    {
        Stored("gone", "undated");

        var result = await ReimportAsync(MyFitnessPalDiary.WithNoCursor(
            Entry("gone", deleted: true), new MyFitnessPalDiaryEntry("undated", "someday", "12:00:00")));

        result.Success.Should().BeTrue();
        _imported.Should().BeEmpty();
        result.ItemsUnreadable.Should().Be(1, "the entry with no usable date keeps its old time");
    }

    [Fact]
    public async Task A_reimport_reports_an_entry_with_no_usable_date_only_when_it_is_stored_in_the_window()
    {
        Stored("in", "before");
        _storedAt["before"] = Now.AddDays(-30);
        MyFitnessPalDiaryEntry[] page = [new("in", "someday"), new("before", "someday"), new("new", "someday")];

        (await ReimportAsync(MyFitnessPalDiary.Of(page), Now.AddDays(-10))).ItemsUnreadable.Should().Be(1);
        _unread.Standing.Keys.Should().Equal("undated:in");
    }

    [Fact]
    public async Task An_entry_with_no_usable_date_stands_after_a_scheduled_sync_until_one_reads_its_date_or_the_source_deletes_it()
    {
        MyFitnessPalDiaryEntry Undated(string id) => new(id, "someday");

        var result = await ScheduledAsync(MyFitnessPalDiary.Of(Undated("fixed"), Undated("deleted"), Undated("same"), Entry("good")));

        result.Success.Should().BeTrue();
        result.ItemsUnreadable.Should().Be(3);
        _imported.Select(e => e.ExternalEntryId).Should().Equal("good");
        _unread.Standing.Keys.Should().BeEquivalentTo("undated:fixed", "undated:deleted", "undated:same");
        _unread.Standing.Values.Should().OnlyContain(r => r.Kind == UnreadRecordKind.Record && r.At == null);

        await ScheduledAsync(MyFitnessPalDiary.Of(Entry("fixed"), Entry("deleted", deleted: true), Undated("same")));

        _unread.Standing.Keys.Should().Equal("undated:same");
    }

    [Theory]
    [InlineData(-11, false)]
    [InlineData(-10, true)]
    [InlineData(-9, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task A_bounded_reimport_is_cut_short_only_by_a_stored_entry_in_its_window(int storedDaysFromNow, bool cutShort)
    {
        Stored("only", "not-reached");
        _storedAt["not-reached"] = Now.AddDays(storedDaysFromNow);

        var result = await ReimportAsync(MyFitnessPalDiary.WithNoCursor(Entry("only")), Now.AddDays(-10));

        result.Success.Should().Be(!cutShort);
        result.Reason.Should().Be(cutShort ? ConnectorSyncReason.ReimportCutShort : null);
    }

    [Fact]
    public async Task A_reimport_marks_every_entry_it_sends_and_no_other_run_does()
    {
        Stored("stored");

        await ReimportAsync(MyFitnessPalDiary.Of(Entry("stored")));
        await ScheduledAsync(MyFitnessPalDiary.Of(Entry("stored")));

        _imported.Select(e => e.IsRecorrection).Should().Equal(true, false);
    }

    /// <summary>The stored entry is older than as many days as the budget names, none of which holds a stored entry.</summary>
    [Fact]
    public async Task A_reimport_asks_for_the_meal_names_only_of_days_that_hold_a_stored_entry()
    {
        Stored("old");
        var newest = new DateOnly(2026, 7, 18);
        MyFitnessPalDiaryEntry[] diary =
        [
            .. Enumerable.Range(0, MyFitnessPalConstants.MaxDiaryDaysPerSync)
                .Select(i => new MyFitnessPalDiaryEntry($"new-{i}", newest.AddDays(-i).ToString("yyyy-MM-dd"))),
            new("old", "2026-01-10"),
        ];
        var reimport = MyFitnessPalDiary.Of(diary).NamingMeal("2026-01-10", "Breakfast");
        var manual = MyFitnessPalDiary.Of(diary).NamingMeal("2026-01-10", "Breakfast");

        await ReimportAsync(reimport);
        _imported.Select(e => (e.ExternalEntryId, e.MealName, e.ConsumedAt.Hour)).Should().Equal(("old", "Breakfast", 8));
        reimport.CallsTo("/v2/diary?").Should().Be(1);

        var fixture = Fixture(manual);
        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = MyFitnessPalConstants.DiaryStart, To = Now.UtcDateTime }, fixture.Config, CancellationToken.None);
        manual.CallsTo("/v2/diary?").Should().Be(MyFitnessPalConstants.MaxDiaryDaysPerSync);
        manual.CallsTo("entry_date=2026-01-10").Should().Be(0);
    }

    /// <summary>The day's totals cover the entry that is not stored too, so the day is still asked for.</summary>
    [Fact]
    public async Task A_reimport_names_a_stored_entry_on_a_day_that_also_holds_one_that_is_not()
    {
        Stored("stored");
        var source = MyFitnessPalDiary.Of(new("stored", "2026-07-18"), new("not-stored", "2026-07-18"))
            .On("/v2/diary?entry_date=2026-07-18", _ => FakeHttpHandler.Json(
                """
                {"items":[{"type":"diary_meal","date":"2026-07-18","diary_meal":"Breakfast",
                  "nutritional_contents":{"energy":{"unit":"calories","value":200},"protein":10}}]}
                """));

        await ReimportAsync(source);

        _imported.Select(e => (e.ExternalEntryId, e.MealName, e.ConsumedAt.Hour)).Should().Equal(("stored", "Breakfast", 8));
    }

    [Fact]
    public async Task A_diary_that_ends_on_the_last_page_allowed_is_a_finished_reimport()
    {
        Stored("last", "gone-from-the-diary");
        var source = MyFitnessPalDiary.OfPages(Pages(MyFitnessPalConstants.MaxPagesPerSync, Entry("last", "2025-03-04T05:06:00Z")));

        var result = await ReimportAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        result.Success.Should().BeTrue();
        result.Reason.Should().BeNull();
        result.UnreadBefore.Should().BeNull();
    }

    /// <summary>The scheduled run after it still walks past its window, so the re-import did not count as its walk.</summary>
    [Fact]
    public async Task A_reimport_that_read_the_whole_diary_withdraws_nothing_and_leaves_that_to_the_next_scheduled_run()
    {
        Stored("kept", "undated", "not-in-the-diary");

        var reimport = await ReimportAsync(MyFitnessPalDiary.Of(
            [Entry("kept"), new MyFitnessPalDiaryEntry("undated", "someday", "12:00:00")]));

        reimport.Success.Should().BeTrue();
        WithdrawalsShouldBe(Times.Never());

        IReadOnlyList<MyFitnessPalDiaryEntry> old = [new("old", "2023-02-01", "12:00:00")];
        IReadOnlyList<MyFitnessPalDiaryEntry>[] walk = [.. Enumerable.Repeat(old, MyFitnessPalConstants.PreWindowPageLookahead + 2)];
        await ScheduledAsync(MyFitnessPalDiary.OfReads(walk, walk));

        WithdrawalsShouldBe(Times.Once());
    }

    [Fact]
    public async Task A_page_that_gives_no_way_to_the_one_before_it_is_not_a_finished_reimport()
    {
        Stored("first", "last", "not-reached");

        var result = await ReimportAsync(MyFitnessPalDiary.WithNoCursorAfter(
            [[Entry("first", "2025-03-04T05:06:00Z")], [Entry("last", "long ago")]]));

        result.Reason.Should().Be(ConnectorSyncReason.ReimportCutShort);
        result.UnreadBefore.Should().Be(new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero));
        _imported.Should().HaveCount(2);
        WithdrawalsShouldBe(Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scheduled_run_that_stops_at_the_page_limit_inside_its_window_stores_what_it_read_and_says_so(bool walkDue)
    {
        if (!walkDue)
            _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;
        var source = MyFitnessPalDiary.WithMoreAfter(Pages(MyFitnessPalConstants.MaxPagesPerSync, Entry("last", "2025-03-04T05:06:00Z")));

        var result = await ScheduledAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        ShouldBeCutShort(result, stored: MyFitnessPalConstants.MaxPagesPerSync);
        _state.Resume.ContainsKey(MyFitnessPalConstants.FullWalkStamp).Should().Be(!walkDue);
    }

    [Fact]
    public async Task A_manual_sync_that_stops_at_the_page_limit_inside_its_range_says_so()
    {
        var fixture = Fixture(MyFitnessPalDiary.WithMoreAfter(Pages(MyFitnessPalConstants.MaxPagesPerSync)));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = MyFitnessPalConstants.DiaryStart, To = Now.UtcDateTime }, fixture.Config, CancellationToken.None);

        ShouldBeCutShort(result, stored: MyFitnessPalConstants.MaxPagesPerSync);
        fixture.Logger.Messages.Should().ContainSingle(m => m.Contains("Stopped after 200 pages"))
            .Which.Should().Contain("window from 1970-01-01 covered: False");
    }

    [Fact]
    public async Task A_scheduled_run_that_is_given_no_way_to_the_page_before_stores_what_it_read_and_says_so() =>
        ShouldBeCutShort(await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(Entry("only"))), stored: 1);

    [Fact]
    public async Task A_run_given_no_way_back_covered_its_window_only_after_the_lookahead_past_it()
    {
        var covered = await ScheduledAsync(MyFitnessPalDiary.WithNoCursorAfter(
            [[Entry("recent")], .. PagesBeforeTheWindow(MyFitnessPalConstants.PreWindowPageLookahead)]));

        ShouldBeCovered(covered, stored: 1);
        _imported.Clear();

        var notCovered = await ScheduledAsync(MyFitnessPalDiary.WithNoCursorAfter(
            [[Entry("recent")], .. PagesBeforeTheWindow(MyFitnessPalConstants.PreWindowPageLookahead - 1)]));

        ShouldBeCutShort(notCovered, stored: 1);
    }

    /// <summary>
    /// The window counts as covered where a run with no walk due would have stopped, whatever the walk read after it.
    /// </summary>
    [Fact]
    public async Task A_full_walk_cut_short_after_it_covered_the_window_succeeds_and_stays_due()
    {
        var before = MyFitnessPalConstants.PreWindowPageLookahead + 1;
        var after = MyFitnessPalConstants.MaxPagesPerSync - before;
        var source = MyFitnessPalDiary.WithMoreAfter(
            [.. PagesBeforeTheWindow(before), .. Pages(after)]);

        var result = await ScheduledAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        ShouldBeCovered(result, stored: after);
        _state.Resume.Should().NotContainKey(MyFitnessPalConstants.FullWalkStamp);
    }

    [Fact]
    public async Task A_reimport_from_a_later_start_that_covered_its_range_and_missed_a_stored_entry_is_cut_short()
    {
        Stored("e1", "not-reached");
        var before = MyFitnessPalConstants.PreWindowPageLookahead;
        var source = MyFitnessPalDiary.WithMoreAfter(
            [.. PagesBeforeTheWindow(before), .. Pages(MyFitnessPalConstants.MaxPagesPerSync - before, Entry("last", "2025-03-04T05:06:00Z"))]);

        var result = await ReimportAsync(source, from: Now.UtcDateTime.AddDays(-7));

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        (result.Success, result.Reason, result.UnreadBefore).Should().Be(
            (false, ConnectorSyncReason.ReimportCutShort, new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero)));
        _imported.Select(e => e.ExternalEntryId).Should().Equal("e1");
        WithdrawalsShouldBe(Times.Never());
    }

    [Theory]
    [InlineData(-3, true)]
    [InlineData(-11, false)]
    public async Task A_reimport_that_stops_past_its_range_is_cut_short_by_a_stored_entry_of_the_range_it_did_not_read(
        int storedDaysAgo, bool cutShort)
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;
        Stored("recent", "further-back");
        _storedAt["further-back"] = Now.AddDays(storedDaysAgo);
        var source = MyFitnessPalDiary.OfPages(
            [[Entry("recent")], .. PagesBeforeTheWindow(MyFitnessPalConstants.PreWindowPageLookahead - 1),
             [new("old", "2023-02-01", "12:00:00", "2025-03-04T05:06:00Z")], [Entry("further-back", "2025-03-03T00:00:00Z")]]);

        var result = await ReimportAsync(source, from: Now.AddDays(-10));

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.PreWindowPageLookahead + 1);
        (result.Success, result.Reason, result.UnreadBefore).Should().Be(cutShort
            ? (false, ConnectorSyncReason.ReimportCutShort, new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero))
            : (true, null, null));
        _imported.Select(e => e.ExternalEntryId).Should().Equal("recent");
    }

    [Fact]
    public async Task A_run_that_covers_its_window_on_the_last_page_allowed_succeeds()
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;
        var inside = MyFitnessPalConstants.MaxPagesPerSync - MyFitnessPalConstants.PreWindowPageLookahead;
        var source = MyFitnessPalDiary.WithMoreAfter(
            [.. Pages(inside), .. PagesBeforeTheWindow(MyFitnessPalConstants.PreWindowPageLookahead)]);

        var result = await ScheduledAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.MaxPagesPerSync);
        ShouldBeCovered(result, stored: inside);
    }

    /// <summary>
    /// Pages run by last change, so an old entry edited lately can stand beside or ahead of the window's own.
    /// Only pages that hold nothing of the window, one after the other, end the read.
    /// </summary>
    [Fact]
    public async Task Old_entries_among_the_recent_ones_do_not_end_the_read()
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;
        var old = PagesBeforeTheWindow(1)[0];
        var source = MyFitnessPalDiary.WithMoreAfter(
            [[.. old, Entry("a")], [.. old, Entry("b")], [.. old, Entry("c")], old, old, [Entry("d")], old, [Entry("e")], old, old, old]);

        var result = await ScheduledAsync(source);

        _imported.Select(e => e.ExternalEntryId).Should().Equal("a", "b", "c", "d", "e");
        ShouldBeCovered(result, stored: 5);
    }

    [Fact]
    public async Task A_page_of_deletions_neither_counts_towards_the_lookahead_nor_restarts_it()
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;
        var source = MyFitnessPalDiary.WithMoreAfter(
            [.. PagesBeforeTheWindow(MyFitnessPalConstants.PreWindowPageLookahead - 1), [Entry("gone", deleted: true)], .. PagesBeforeTheWindow(1)]);

        var result = await ScheduledAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.PreWindowPageLookahead + 1);
        ShouldBeCovered(result, stored: 0);
    }

    [Fact]
    public async Task A_run_cut_short_that_could_not_store_what_it_read_does_not_say_that_it_stored_it()
    {
        _publishAnswer = null;

        var result = await ScheduledAsync(MyFitnessPalDiary.WithNoCursor(Entry("only")));

        (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.PublishFailed));
    }

    /// <summary>The first run walks the whole diary, so the second is free to stop past the window.</summary>
    [Fact]
    public async Task A_scheduled_run_that_stops_past_its_window_withdraws_nothing()
    {
        Stored("not-in-the-diary");
        await ScheduledAsync(MyFitnessPalDiary.Of([Entry("recent")]));
        WithdrawalsShouldBe(Times.Once());
        var source = MyFitnessPalDiary.WithMoreAfter(Pages(1, new MyFitnessPalDiaryEntry("old", "2023-02-01", "12:00:00")));

        var result = await ScheduledAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(MyFitnessPalConstants.PreWindowPageLookahead);
        result.Success.Should().BeTrue();
        WithdrawalsShouldBe(Times.Once());
    }

    [Fact]
    public async Task A_reimport_that_could_not_store_what_it_read_does_not_say_that_it_moved_it()
    {
        _publishAnswer = null;
        Stored("only", "not-reached");

        var result = await ReimportAsync(MyFitnessPalDiary.WithNoCursor(Entry("only", "2025-03-04T05:06:00Z")));

        result.Success.Should().BeFalse();
        result.Reason.Should().NotBe(ConnectorSyncReason.ReimportCutShort);
        result.UnreadBefore.Should().BeNull();
    }
}
