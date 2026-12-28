using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>
/// A scheduled run withdraws a stored entry only when two reads of the whole diary do not mention it, and
/// records the full read only when nothing is left to withdraw.
/// </summary>
public class MyFitnessPalWithdrawalTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);

    private readonly Mock<IMetadataPublisher> _store = new();
    private readonly InMemoryConnectorStateStore _state = new();

    /// <summary>The entries stored for 2026-07-18 12:00 that are not withdrawn.</summary>
    private readonly HashSet<string> _pending = ["kept"];
    private readonly List<string> _withdrawn = [];
    private readonly List<ConnectorFoodEntryImport> _imported = [];
    private bool _findFails;
    private bool _withdrawalFails;

    public MyFitnessPalWithdrawalTests()
    {
        _store.Setup(p => p.PublishConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<ConnectorFoodEntryImport> batch, string _, WriteOrigin _, CancellationToken _) => _imported.AddRange(batch))
            .ReturnsAsync([]);
        _store.Setup(p => p.GetFoodEntriesByIdAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _store.Setup(p => p.FindMissingConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> present, DateTimeOffset from, DateTimeOffset to, string _, CancellationToken _) =>
                _findFails ? null : MissingFrom(present, from, to));
        _store.Setup(p => p.ReconcileConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> present, DateTimeOffset from, DateTimeOffset to, string _, WriteOrigin _, CancellationToken _) =>
            {
                if (_withdrawalFails)
                    return null;
                var gone = MissingFrom(present, from, to);
                _withdrawn.AddRange(gone);
                _pending.ExceptWith(gone);
                return gone.Count;
            });
    }

    private List<string> MissingFrom(IEnumerable<string> present, DateTimeOffset from, DateTimeOffset to)
    {
        var storedAt = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.Zero);
        return from <= storedAt && storedAt <= to ? [.. _pending.Except(present)] : [];
    }

    private async Task<SyncResult> SyncAsync(FakeHttpHandler source, DateTime? from = null, CancellationToken cancellationToken = default)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(_store.Object);
        publisher.Setup(p => p.State).Returns(_state);
        var fixture = new MyFitnessPalClockTests.Fixture(new FakeTimeProvider(Now), [], publisher.Object, source);
        return await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, DataTypes = [SyncDataType.Food] }, fixture.Config, cancellationToken);
    }

    private bool FullReadRecorded => _state.Resume.ContainsKey(MyFitnessPalConstants.FullWalkStamp);

    private static MyFitnessPalDiaryEntry Entry(string id, bool deleted = false) =>
        new(id, "2026-07-18", "12:00:00", Deleted: deleted);

    [Fact]
    public async Task A_diary_that_still_has_every_entry_is_read_once()
    {
        var source = MyFitnessPalDiary.Of(Entry("kept"));

        await SyncAsync(source);

        MyFitnessPalDiary.PagesRead(source).Should().Be(1);
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeTrue();
    }

    [Theory]
    [InlineData("someday")]
    [InlineData("")]
    public async Task An_entry_sent_with_no_usable_date_is_kept(string date)
    {
        _pending.Add("undated");
        var source = MyFitnessPalDiary.Of(Entry("kept"), new("undated", date, "12:00:00"));

        await SyncAsync(source);

        _withdrawn.Should().BeEmpty();
        MyFitnessPalDiary.PagesRead(source).Should().Be(1);
        FullReadRecorded.Should().BeTrue();
    }

    [Fact]
    public async Task An_entry_that_neither_read_mentions_is_withdrawn()
    {
        _pending.Add("gone");
        var source = MyFitnessPalDiary.Of(Entry("kept"));

        var result = await SyncAsync(source);

        result.Success.Should().BeTrue();
        _withdrawn.Should().Equal("gone");
        MyFitnessPalDiary.PagesRead(source).Should().Be(2);
        FullReadRecorded.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_reported_as_deleted_is_withdrawn(bool othersLeft)
    {
        _pending.Clear();
        _pending.Add("gone");
        MyFitnessPalDiaryEntry[] page = othersLeft ? [Entry("kept"), Entry("gone", deleted: true)] : [Entry("gone", deleted: true)];

        await SyncAsync(MyFitnessPalDiary.Of(page));

        _withdrawn.Should().Equal("gone");
    }

    [Fact]
    public async Task An_entry_reported_as_deleted_that_still_has_its_fields_is_withdrawn_and_not_imported()
    {
        _pending.Clear();
        _pending.Add("gone");

        var result = await SyncAsync(MyFitnessPalDiary.Answering(
            """
            {"data":{"batchSync":{"foodDiaryEntries":{"edges":[{
              "node":{"__typename":"ActiveFoodDiaryEntry","id":"gone","date":"2026-07-18","consumedAt":"12:00:00",
                "quantity":1,"consumedNutrientSet":{"totalCarbohydrates":30}},
              "syncEdgeInfo":{"operation":"DELETE"}}],"pageInfo":{"hasPreviousPage":false}}}}}
            """));

        result.ItemsSynced[SyncDataType.Food].Should().Be(0);
        _withdrawn.Should().Equal("gone");
    }

    [Fact]
    public async Task An_entry_in_a_state_other_than_active_is_withdrawn_though_no_operation_says_it_was_deleted()
    {
        _pending.Add("gone");

        await SyncAsync(MyFitnessPalDiary.Of(Entry("kept"), Entry("gone", deleted: true) with { SyncInfo = false }));

        _withdrawn.Should().Equal("gone");
    }

    /// <summary>The entry sat on the second page when the first was read, and was on the first by the time the second was.</summary>
    [Fact]
    public async Task An_entry_edited_while_the_diary_was_read_is_kept_and_one_that_is_gone_is_not()
    {
        _pending.UnionWith(["edited", "gone"]);
        var source = MyFitnessPalDiary.OfReads(
            [[Entry("newest")], [Entry("kept")]],
            [[Entry("edited"), Entry("newest")], [Entry("kept")]]);

        await SyncAsync(source);

        _withdrawn.Should().Equal("gone");
        _pending.Should().BeEquivalentTo("kept", "edited");
        MyFitnessPalDiary.PagesRead(source).Should().Be(4);
    }

    [Fact]
    public async Task The_second_read_goes_to_the_end_of_the_diary_also_when_no_full_read_is_due()
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime.AddHours(-1);
        _pending.Add("edited");
        IReadOnlyList<MyFitnessPalDiaryEntry> old = [new("old", "2023-02-01", "12:00:00")];
        IReadOnlyList<MyFitnessPalDiaryEntry>[] second =
            [.. Enumerable.Repeat(old, MyFitnessPalConstants.PreWindowPageLookahead + 1), [Entry("kept"), Entry("edited")]];

        await SyncAsync(MyFitnessPalDiary.OfReads([[Entry("kept")]], second));

        _withdrawn.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_withdrawal_that_failed_is_tried_again_by_the_next_run(bool onFind)
    {
        _pending.Add("gone");
        (_findFails, _withdrawalFails) = (onFind, !onFind);

        (await SyncAsync(MyFitnessPalDiary.Of(Entry("kept")))).Success.Should().BeTrue();

        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();

        (_findFails, _withdrawalFails) = (false, false);
        await SyncAsync(MyFitnessPalDiary.Of(Entry("kept")));

        _withdrawn.Should().Equal("gone");
        FullReadRecorded.Should().BeTrue();
    }

    /// <summary>An answer with no entries at all, after one that had some, is no evidence.</summary>
    [Fact]
    public async Task A_second_read_that_answers_with_nothing_withdraws_nothing_and_is_tried_again()
    {
        _pending.Add("gone");

        await SyncAsync(MyFitnessPalDiary.OfReads([[Entry("kept")]], [[]]));

        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();
    }

    [Fact]
    public async Task A_run_more_than_a_day_after_the_last_full_read_withdraws_again()
    {
        _state.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime.AddHours(-25);
        _pending.Add("gone");
        var old = new MyFitnessPalDiaryEntry("old", "2023-02-01", "12:00:00");
        IReadOnlyList<MyFitnessPalDiaryEntry>[] diary = [[Entry("kept")], .. Enumerable.Repeat<IReadOnlyList<MyFitnessPalDiaryEntry>>([old], 6)];

        await SyncAsync(MyFitnessPalDiary.OfReads(diary, diary));

        _withdrawn.Should().Equal("gone");
    }

    /// <summary>
    /// The run that reaches the day stores it again. The diary answers for the entry, so no second read is needed,
    /// nor one to the end of the diary.
    /// </summary>
    [Theory]
    [InlineData("2026-07-25", null)]
    [InlineData("2026-07-25", "12:00:00")]
    [InlineData("2026-07-21", "11:00:00")]
    public async Task An_entry_moved_further_ahead_than_a_run_imports_is_taken_off_its_old_day(string date, string? time)
    {
        _pending.UnionWith(["planned", "not-read"]);
        var source = MyFitnessPalDiary.WithNoCursor(Entry("kept"), new("planned", date, time));

        await SyncAsync(source);

        _withdrawn.Should().Equal("planned");
        MyFitnessPalDiary.PagesRead(source).Should().Be(1);
    }

    [Theory]
    [InlineData("""{"hasPreviousPage":null}""")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task A_page_that_does_not_say_that_the_diary_ends_is_no_proof_that_an_entry_is_gone(string pageInfo)
    {
        _pending.Add("not-read");
        const string edge = """{"node":{"id":"kept","date":"2026-07-18","consumedAt":"12:00:00","consumedNutrientSet":{"totalCarbohydrates":30}}}""";
        var source = MyFitnessPalDiary.Answering(
            """{"data":{"batchSync":{"foodDiaryEntries":{"edges":[EDGE],"pageInfo":INFO}}}}"""
                .Replace("EDGE", edge).Replace("INFO", pageInfo));

        var result = await SyncAsync(source);

        result.ItemsSynced[SyncDataType.Food].Should().Be(1);
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();
    }

    /// <summary>With no reported time the hour is a guess, which alone does not say that the entry moved.</summary>
    [Fact]
    public async Task An_entry_with_no_time_on_the_last_day_of_the_window_is_kept()
    {
        _pending.Add("tomorrow");

        await SyncAsync(MyFitnessPalDiary.Of(Entry("kept"), new MyFitnessPalDiaryEntry("tomorrow", "2026-07-21")));

        _withdrawn.Should().BeEmpty();
    }

    /// <summary>The run is judged by its first read, which reached the end of the diary.</summary>
    [Fact]
    public async Task A_second_read_that_is_cut_short_withdraws_nothing_and_leaves_the_sync_a_success()
    {
        _pending.Add("gone");
        var whole = MyFitnessPalDiary.Of(Entry("kept"));
        var cutShort = MyFitnessPalDiary.WithNoCursor(Entry("kept"));
        var pages = 0;
        var source = new FakeHttpHandler()
            .OnAsync("/oauth2/token", (request, ct) => new HttpMessageInvoker(whole).SendAsync(request, ct))
            .OnAsync("/graphql", (request, ct) =>
                new HttpMessageInvoker(++pages == 1 ? whole : cutShort).SendAsync(request, ct));

        var result = await SyncAsync(source);

        pages.Should().Be(2);
        (result.Success, result.Reason).Should().Be((true, null));
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();
    }

    [Fact]
    public async Task A_run_cancelled_during_the_second_read_ends_as_cancelled()
    {
        _pending.Add("gone");
        using var cancellation = new CancellationTokenSource();
        var diary = MyFitnessPalDiary.Of(Entry("kept"));
        var pages = 0;
        var source = new FakeHttpHandler()
            .OnAsync("/oauth2/token", (request, ct) => new HttpMessageInvoker(diary).SendAsync(request, ct))
            .OnAsync("/graphql", (request, ct) =>
            {
                if (++pages > 1)
                    cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                return new HttpMessageInvoker(diary).SendAsync(request, ct);
            });

        await this.Invoking(t => t.SyncAsync(source, cancellationToken: cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();

        pages.Should().Be(2);
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();
    }

    /// <summary>What the first read brought is stored by then, so the run has not failed.</summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(null)]
    public async Task A_second_read_that_fails_leaves_the_sync_a_success_and_is_tried_again(HttpStatusCode? status)
    {
        _pending.Add("gone");
        var diary = MyFitnessPalDiary.Of(Entry("kept"));
        var pages = 0;
        var source = new FakeHttpHandler()
            .OnAsync("/oauth2/token", (request, ct) => new HttpMessageInvoker(diary).SendAsync(request, ct))
            .OnAsync("/graphql", (request, ct) => ++pages == 1
                ? new HttpMessageInvoker(diary).SendAsync(request, ct)
                : status is { } refused
                    ? Task.FromResult(FakeHttpHandler.Status(refused))
                    : throw new TaskCanceledException("timed out"));

        var result = await SyncAsync(source);

        pages.Should().BeGreaterThan(1);
        result.Success.Should().BeTrue();
        result.ItemsSynced[SyncDataType.Food].Should().Be(1);
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeFalse();
    }

    private const string KeptEdge =
        """{"node":{"__typename":"ActiveFoodDiaryEntry","id":"kept","date":"2026-07-18","consumedAt":"12:00:00","quantity":1,"consumedNutrientSet":{"totalCarbohydrates":30}},"syncEdgeInfo":{"operation":"UPSERT"}}""";

    private static string Page(params string[] edges) =>
        $$$"""{"data":{"batchSync":{"foodDiaryEntries":{"edges":[{{{string.Join(',', edges)}}}],"pageInfo":{"hasPreviousPage":false} } } } }""";

    /// <summary>The source still has such an entry, and nothing says which stored one it is.</summary>
    [Theory]
    [InlineData("""{"node":null,"syncEdgeInfo":{"operation":"UPSERT"}}""")]
    [InlineData("""{"node":null}""")]
    [InlineData("""{"node":{"__typename":"ActiveFoodDiaryEntry","id":null,"date":"2026-07-18"}}""")]
    [InlineData("""{"node":{"__typename":"ActiveFoodDiaryEntry","date":"2026-07-18"}}""")]
    [InlineData("null")]
    public async Task An_unreadable_entry_withdraws_nothing_and_the_rest_is_stored(string edge)
    {
        _pending.Add("missing");
        var source = MyFitnessPalDiary.Answering(Page(edge, KeptEdge));

        var result = await SyncAsync(source);

        _withdrawn.Should().BeEmpty();
        _imported.Select(e => e.ExternalEntryId).Should().Equal("kept");
        (result.Success, result.ItemsUnreadable).Should().Be((true, 1));
        MyFitnessPalDiary.PagesRead(source).Should().Be(1);
        FullReadRecorded.Should().BeTrue("an account that always has one would otherwise read its whole diary at every sync");
    }

    [Fact]
    public async Task A_null_entry_that_is_reported_as_deleted_is_no_unreadable_one()
    {
        _pending.Add("gone");

        var result = await SyncAsync(MyFitnessPalDiary.Answering(
            Page("""{"node":null,"syncEdgeInfo":{"operation":"DELETE"}}""", KeptEdge)));

        _withdrawn.Should().Equal("gone");
        result.ItemsUnreadable.Should().Be(0);
    }

    [Fact]
    public async Task An_unreadable_entry_in_the_second_read_only_withdraws_nothing()
    {
        _pending.Add("missing");
        var pages = 0;
        var first = MyFitnessPalDiary.Of(Entry("kept"));
        var source = new FakeHttpHandler()
            .OnAsync("/oauth2/token", (request, ct) => new HttpMessageInvoker(first).SendAsync(request, ct))
            .On("/graphql", _ => FakeHttpHandler.Json(++pages == 1 ? Page(KeptEdge) : Page("null", KeptEdge)));

        await SyncAsync(source);

        pages.Should().Be(2);
        _withdrawn.Should().BeEmpty();
        FullReadRecorded.Should().BeTrue();
    }

    private static readonly DateTime LongAgo = new(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The lookback alone would leave the entries a person deleted here to import them again.</summary>
    [Fact]
    public async Task The_first_scheduled_run_after_a_delete_reads_back_to_the_oldest_deleted_entry_and_only_that_one_does()
    {
        _state.Resume[ConnectorReimport.FromStamp] = LongAgo;
        MyFitnessPalDiaryEntry[] diary =
            [Entry("kept"), new("deleted", "2024-03-01", "12:00:00"), new("never-here", "2024-02-01", "12:00:00")];

        await SyncAsync(MyFitnessPalDiary.Of(diary));

        _imported.Select(e => (e.ExternalEntryId, e.IsHistory)).Should().Equal(("kept", false), ("deleted", true));
        _state.Resume.Should().NotContainKey(ConnectorReimport.FromStamp);

        _imported.Clear();
        await SyncAsync(MyFitnessPalDiary.Of(diary));
        _imported.Select(e => e.ExternalEntryId).Should().Equal("kept");
    }

    /// <summary>It was stored as a dinner, and comes back with neither a time nor a meal name, so it is read as midday.</summary>
    [Fact]
    public async Task The_oldest_deleted_entry_comes_back_also_at_an_earlier_hour_of_its_day()
    {
        _state.Resume[ConnectorReimport.FromStamp] = LongAgo.AddHours(18);

        await SyncAsync(MyFitnessPalDiary.Of(new MyFitnessPalDiaryEntry("dinner", "2024-03-01")));

        _imported.Select(e => e.ExternalEntryId).Should().Equal("dinner");
    }

    [Fact]
    public async Task A_run_from_a_later_time_a_caller_named_leaves_the_deleted_entries_owed()
    {
        _state.Resume[ConnectorReimport.FromStamp] = LongAgo;

        await SyncAsync(MyFitnessPalDiary.Of(Entry("kept")), from: Now.UtcDateTime.AddDays(-4));

        _state.Resume[ConnectorReimport.FromStamp].Should().Be(LongAgo);
    }

    [Fact]
    public async Task A_start_inside_the_lookback_does_not_shorten_it()
    {
        _state.Resume[ConnectorReimport.FromStamp] = Now.UtcDateTime.AddHours(-1);

        await SyncAsync(MyFitnessPalDiary.Of(Entry("kept")));

        _imported.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_did_not_store_or_read_the_deleted_entries_leaves_them_owed(bool publishFails)
    {
        _state.Resume[ConnectorReimport.FromStamp] = LongAgo;
        if (publishFails)
            _store.Setup(p => p.PublishConnectorFoodEntriesAsync(
                    It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<ConnectorFoodEntry>?)null);

        await SyncAsync(publishFails ? MyFitnessPalDiary.Of(Entry("kept")) : MyFitnessPalDiary.WithNoCursor(Entry("kept")));

        _state.Resume[ConnectorReimport.FromStamp].Should().Be(LongAgo);
    }
}
