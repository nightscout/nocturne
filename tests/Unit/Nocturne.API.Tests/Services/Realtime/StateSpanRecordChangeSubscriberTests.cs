using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Unit.Services.Realtime;

/// <summary>
/// <see cref="StateSpanRecordChangeSubscriber"/> sends the spans of a live write through
/// <see cref="StateSpanBroadcast"/>, and nothing for a backfill, a category no scope reads or a change
/// that names no span.
/// </summary>
public class StateSpanRecordChangeSubscriberTests
{
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(string Kind, string Category, object Payload)> _sent = [];

    public StateSpanRecordChangeSubscriberTests()
    {
        _broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((c, p) => _sent.Add(("create", c, p))).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((c, p) => _sent.Add(("update", c, p))).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((c, p) => _sent.Add(("delete", c, p))).Returns(Task.CompletedTask);
    }

    private static StateSpan Span(StateSpanCategory category, string? id = null) => new()
    {
        Id = id ?? Guid.NewGuid().ToString(),
        Category = category,
        State = "Custom",
        StartTimestamp = DateTime.UtcNow,
    };

    private Task PublishAsync(
        WriteOrigin origin,
        IReadOnlyList<StateSpan>? created = null,
        IReadOnlyList<StateSpan>? updated = null,
        IReadOnlyList<StateSpan>? deleted = null) =>
        new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            RecordsChanged.Of(origin, created, updated, deleted), CancellationToken.None);

    private static object? Prop(object payload, string name) => payload.GetType().GetProperty(name)!.GetValue(payload);

    [Fact]
    public void It_announces_after_the_caches_are_cleared()
    {
        new StateSpanRecordChangeSubscriber(_broadcast.Object).Stage.Should().Be(RecordChangeStage.Announce);
    }

    [Fact]
    public async Task A_change_that_only_hides_a_stored_span_is_sent_as_its_delete()
    {
        var span = Span(StateSpanCategory.Override);
        span.RecordId = Guid.CreateVersion7();

        await new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            new RecordsChanged(
            [
                new RecordTypeChange(typeof(StateSpan), WriteOrigin.Live, [], [], []) { Hidden = [span.RecordId.Value], Replaced = [span] },
            ]),
            CancellationToken.None);

        _sent.Should().ContainSingle().Which.Kind.Should().Be("delete");
    }

    [Fact]
    public async Task A_live_create_is_sent_as_a_state_span_record_of_its_category()
    {
        var span = Span(StateSpanCategory.Override);

        await PublishAsync(WriteOrigin.Live, created: [span]);

        var (kind, category, payload) = _sent.Should().ContainSingle().Subject;
        (kind, category).Should().Be(("create", RealtimeCategories.Care));
        Prop(payload, "colName").Should().Be(RealtimeCategories.Care);
        Prop(payload, "recordType").Should().Be(StateSpanBroadcast.RecordType);
        Prop(payload, "doc").Should().BeSameAs(span);
    }

    [Fact]
    public async Task A_live_update_is_sent_as_an_update()
    {
        var span = Span(StateSpanCategory.PumpMode);

        await PublishAsync(WriteOrigin.Live, updated: [span]);

        var (kind, category, payload) = _sent.Should().ContainSingle().Subject;
        (kind, category).Should().Be(("update", RealtimeCategories.Device));
        Prop(payload, "doc").Should().BeSameAs(span);
    }

    [Fact]
    public async Task A_span_the_write_left_hidden_is_sent_as_the_delete_of_its_id()
    {
        var hidden = Span(StateSpanCategory.Override);
        hidden.RecordId = Guid.CreateVersion7();
        var replaced = Span(StateSpanCategory.Override);
        replaced.RecordId = Guid.CreateVersion7();
        var shown = Span(StateSpanCategory.Override);
        shown.RecordId = Guid.CreateVersion7();

        await new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            new RecordsChanged(
            [
                new RecordTypeChange(typeof(StateSpan), WriteOrigin.Live, [hidden, shown], [], [])
                {
                    Hidden = [hidden.RecordId.Value, replaced.RecordId.Value],
                    Replaced = [replaced],
                },
            ]),
            CancellationToken.None);

        _sent.Select(s => s.Kind).Should().Equal("create", "delete", "delete");
        Prop(_sent[0].Payload, "doc").Should().BeSameAs(shown);
        _sent.Skip(1).Select(s => Prop(s.Payload, "id")).Should().Equal(hidden.Id, replaced.Id);
    }

    [Fact]
    public async Task An_edited_span_that_reads_hide_is_sent_as_the_delete_of_its_id()
    {
        var hidden = Span(StateSpanCategory.Override);
        hidden.RecordId = Guid.CreateVersion7();

        await new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            new RecordsChanged(
                [new RecordTypeChange(typeof(StateSpan), WriteOrigin.Live, [], [hidden], []) { Hidden = [hidden.RecordId.Value] }]),
            CancellationToken.None);

        var (kind, _, payload) = _sent.Should().ContainSingle().Subject;
        kind.Should().Be("delete");
        Prop(payload, "id").Should().Be(hidden.Id);
    }

    [Fact]
    public async Task A_span_written_again_under_the_id_of_a_deleted_one_is_not_deleted()
    {
        var id = Guid.NewGuid().ToString();

        await PublishAsync(
            WriteOrigin.Live,
            created: [Span(StateSpanCategory.Override, id)],
            deleted: [Span(StateSpanCategory.Override, id)]);

        _sent.Should().ContainSingle().Which.Kind.Should().Be("create");
    }

    [Fact]
    public async Task A_live_delete_is_sent_by_id_to_the_category_the_span_rode()
    {
        var span = Span(StateSpanCategory.Override);

        await PublishAsync(WriteOrigin.Live, deleted: [span]);

        var (kind, category, payload) = _sent.Should().ContainSingle().Subject;
        (kind, category).Should().Be(("delete", RealtimeCategories.Care));
        Prop(payload, "id").Should().Be(span.Id);
        Prop(payload, "recordType").Should().Be(StateSpanBroadcast.RecordType);
    }

    [Fact]
    public async Task A_span_moved_to_another_broadcast_category_is_deleted_from_the_old_one_and_updated_in_the_new()
    {
        var id = Guid.NewGuid().ToString();

        await PublishAsync(
            WriteOrigin.Live,
            updated: [Span(StateSpanCategory.PumpMode, id)],
            deleted: [Span(StateSpanCategory.Override, id)]);

        _sent.Select(s => (s.Kind, s.Category)).Should().BeEquivalentTo(
            [("update", RealtimeCategories.Device), ("delete", RealtimeCategories.Care)]);
    }

    [Fact]
    public async Task A_span_moved_between_categories_of_one_broadcast_category_is_not_deleted_from_it()
    {
        var id = Guid.NewGuid().ToString();

        await PublishAsync(
            WriteOrigin.Live,
            updated: [Span(StateSpanCategory.TemporaryTarget, id)],
            deleted: [Span(StateSpanCategory.Override, id)]);

        _sent.Should().ContainSingle().Which.Kind.Should().Be("update");
    }

    [Fact]
    public async Task A_deleted_span_is_sent_beside_an_unrelated_update()
    {
        await PublishAsync(
            WriteOrigin.Live,
            updated: [Span(StateSpanCategory.Override)],
            deleted: [Span(StateSpanCategory.Override)]);

        _sent.Select(s => s.Kind).Should().BeEquivalentTo(["update", "delete"]);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task A_backfill_sends_nothing(bool create, bool update, bool delete)
    {
        IReadOnlyList<StateSpan> spans = [Span(StateSpanCategory.Override)];

        await PublishAsync(
            WriteOrigin.Backfill,
            created: create ? spans : null,
            updated: update ? spans : null,
            deleted: delete ? spans : null);

        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_span_of_a_category_no_scope_reads_sends_nothing()
    {
        await PublishAsync(WriteOrigin.Live, created: [Span((StateSpanCategory)int.MaxValue)]);

        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_change_of_another_record_type_sends_nothing()
    {
        await new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            RecordsChanged.Of<Treatment>(WriteOrigin.Live, created: [new Treatment { Id = "t" }]),
            CancellationToken.None);

        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_change_that_names_no_span_sends_nothing()
    {
        await new StateSpanRecordChangeSubscriber(_broadcast.Object).OnChangedAsync(
            RecordsChanged.Written([typeof(StateSpan)]), CancellationToken.None);

        _broadcast.VerifyNoOtherCalls();
    }
}
