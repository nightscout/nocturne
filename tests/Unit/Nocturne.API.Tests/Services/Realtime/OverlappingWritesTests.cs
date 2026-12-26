using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Realtime;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>How writes that overlap find each other, and how much memory that takes.</summary>
[Trait("Category", "Unit")]
public sealed class OverlappingWritesTests
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenant = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Row = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid OtherRow = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly RecentWrites _recent;

    public OverlappingWritesTests() => _recent = new RecentWrites(_clock);

    [Fact]
    public async Task A_write_nothing_overlapped_reads_nothing()
    {
        Writer().Note([Row]);
        var writer = Writer();
        var concurrent = Writer();
        writer.Note([Row]);
        concurrent.Note([OtherRow]);
        Writer(OtherTenant).Note([Row]);

        (await CorrectedAsync(writer, Row)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_write_corrects_the_rows_another_one_changed_since_it_began()
    {
        var writer = Writer();
        writer.Note([Row, OtherRow]);
        Writer().Note([Row]);
        writer.Note([Row]);

        (await CorrectedAsync(writer, Row, OtherRow)).Should().ContainSingle().Which.Should().Equal(Row);
    }

    [Fact]
    public async Task A_change_during_a_correction_is_corrected_too()
    {
        var writer = Writer();
        var other = Writer();
        other.Note([Row]);
        var reads = 0;

        await writer.CorrectAsync([Row], _ =>
        {
            if (++reads == 1)
                other.Note([Row]);
            return Task.CompletedTask;
        });

        reads.Should().Be(2);
    }

    [Fact]
    public async Task A_correction_whose_read_fails_is_given_up()
    {
        var writer = Writer();
        Writer().Note([Row]);
        var reads = 0;

        await writer.CorrectAsync([Row], _ =>
        {
            reads++;
            throw new DbUpdateException("unreachable");
        });

        reads.Should().Be(1);
    }

    [Fact]
    public void Notes_are_forgotten_after_the_time_they_are_kept()
    {
        Writer().Note([Row]);
        Writer(OtherTenant).Note([Row]);
        _clock.Advance(RecentWrites.Kept + TimeSpan.FromSeconds(1));

        Writer().Note([OtherRow]);

        _recent.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_row_noted_again_is_kept_from_its_last_note()
    {
        var writer = Writer();
        var other = Writer();
        other.Note([Row]);
        _clock.Advance(RecentWrites.Kept - TimeSpan.FromMinutes(1));
        other.Note([Row]);
        _clock.Advance(TimeSpan.FromMinutes(2));
        other.Note([OtherRow]);

        (await CorrectedAsync(writer, Row)).Should().ContainSingle();
    }

    [Fact]
    public void A_large_batch_keeps_the_latest_notes_of_its_tenant_alone()
    {
        Writer(OtherTenant).Note([Row]);

        Writer().Note([.. Enumerable.Range(0, RecentWrites.NotesPerTenant + 500).Select(_ => Guid.NewGuid())]);

        _recent.Count.Should().Be(RecentWrites.NotesPerTenant + 1);
    }

    [Fact]
    public void Of_two_overlapping_writers_one_creates_the_document()
    {
        var first = Writer();
        var second = Writer();
        first.Note([Row]);
        second.Note([Row]);

        first.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Unknown);

        first.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Here, "the create is its own");
        second.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Coming);
        second.Sent();
        second.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Coming, "the first is to send it");
        first.Sent();
        second.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Here);
        second.Tell([Row], "b", Documents("b"), creates: true).Should().Be(Telling.Elsewhere);
        Writer().Tell([Row], "b", Documents("b"), creates: true).Should().Be(Telling.Unknown, "it began after the event");
    }

    [Fact]
    public void A_record_that_moves_to_another_document_of_one_write_is_held_there()
    {
        var first = Writer();
        var second = Writer();
        first.Note([Row]);
        first.Tell([Row], "a", Documents("a"), creates: true);

        second.Tell([Row], "b", Documents("a", "b"), creates: false).Should().Be(Telling.Moved);
        second.Sent();

        first.Tell([Row], "b", Documents("b"), creates: false).Should().Be(Telling.Here);
    }

    /// <summary>The delete names the document, and the copy it promotes carries the same mark.</summary>
    [Fact]
    public void A_deleted_document_is_forgotten_for_every_copy_it_held()
    {
        var first = Writer();
        var second = Writer();
        first.Note([Row, OtherRow]);
        first.Tell([Row, OtherRow], "a", Documents("a"), creates: true);
        Writer(OtherTenant).Forget(Documents("a"), _recent.Next());
        second.Tell([OtherRow], "b", Documents("b"), creates: false).Should().Be(Telling.Elsewhere);

        first.Forget(Documents("a"), _recent.Next());

        second.Tell([OtherRow], "b", Documents("b"), creates: false).Should().Be(Telling.Unknown);
    }

    /// <summary>The document is created again in a new row, which a writer that began after the first create stored.</summary>
    [Fact]
    public void A_document_asked_about_again_is_told_to_writers_that_began_since()
    {
        var first = Writer();
        first.Note([Row]);
        first.Tell([Row], "a", Documents("a"), creates: true);
        first.Sent();
        var later = Writer();
        later.Note([OtherRow]);

        first.Tell([OtherRow, Row], "a", Documents("a"), creates: true).Should().Be(Telling.Here);

        later.Tell([OtherRow], "a", Documents("a"), creates: true).Should().Be(Telling.Here);
    }

    [Fact]
    public void A_copy_in_another_document_stays_there_when_a_document_is_asked_about_again()
    {
        var writer = Writer();
        writer.Note([Row, OtherRow]);
        writer.Tell([Row], "a", Documents("a"), creates: true);
        writer.Tell([OtherRow], "b", Documents("b"), creates: true);

        writer.Tell([Row, OtherRow], "a", Documents("a"), creates: true).Should().Be(Telling.Here);

        writer.Tell([OtherRow], "b", Documents("b"), creates: false).Should().Be(Telling.Here);
    }

    /// <summary>Clients can have received the delete and the create in either order, so the sender of the create corrects it.</summary>
    [Fact]
    public async Task A_document_deleted_while_another_write_sends_its_create_is_the_senders_to_correct()
    {
        var sender = Writer();
        var deleter = Writer();
        sender.Note([Row]);
        sender.Tell([Row], "a", Documents("a"), creates: true);

        deleter.Forget(Documents("a"), _recent.Next()).Should().BeEmpty();

        Writer().Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Coming);
        sender.Sent().Should().Equal(new CrossedRow("a", Row));
        (await CorrectedAsync(sender, Row)).Should().ContainSingle();
        sender.Sent().Should().BeEmpty();
        sender.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Unknown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_document_created_while_its_delete_was_sent_is_the_deleters_to_correct(bool during)
    {
        var sender = Writer();
        var deleter = Writer();
        sender.Note([Row]);
        sender.Tell([Row], "a", Documents("a"), creates: true);
        var before = _recent.Next();
        sender.Sent();
        var after = _recent.Next();

        deleter.Forget(Documents("a"), during ? before : after).Should().HaveCount(during ? 1 : 0);

        Writer().Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Unknown);
    }

    [Fact]
    public void A_document_deleted_and_created_again_by_one_write_is_on_its_way()
    {
        var writer = Writer();
        writer.Note([Row]);
        writer.Tell([Row], "a", Documents("a"), creates: true);
        writer.Sent();

        writer.Tell([Row], "a", Documents("a"), creates: true, recreates: true).Should().Be(Telling.Here);

        Writer().Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Coming);
    }

    [Fact]
    public async Task A_later_write_of_a_long_scope_is_not_overlapped_by_what_came_before_it()
    {
        var scope = Writer();
        var other = Writer();
        other.Note([Row]);
        other.Tell([Row], "a", Documents("a"), creates: true);

        var began = scope.Begin();

        scope.Tell([Row], "b", Documents("b"), creates: false, began).Should().Be(Telling.Unknown);
        var reads = 0;
        await scope.CorrectAsync([Row], _ =>
        {
            reads++;
            return Task.CompletedTask;
        }, began);
        reads.Should().Be(0);
    }

    [Fact]
    public void An_update_does_not_count_as_the_create()
    {
        var first = Writer();
        var second = Writer();
        first.Note([Row]);
        second.Note([Row]);

        second.Tell([Row], "a", Documents("a"), creates: false).Should().Be(Telling.Unknown);

        first.Tell([Row], "a", Documents("a"), creates: true).Should().Be(Telling.Unknown, "a client dropped the update");
    }

    [Fact]
    public void A_write_finds_the_documents_told_since_it_began_and_still_held()
    {
        var earlier = Writer();
        earlier.Note([Row]);
        earlier.Tell([Row], "a", Documents("a"), creates: true);
        var writer = Writer();
        var began = writer.Begin();
        writer.ToldIn([Row, OtherRow], began).Should().BeEmpty("clients held it before the write");

        var other = Writer();
        other.Note([OtherRow]);
        other.Tell([OtherRow], "b", Documents("b"), creates: true);
        other.Sent();

        writer.ToldIn([Row, OtherRow], began).Should().Equal((OtherRow, "b"));
        writer.ToldIn([Row], began).Should().BeEmpty();
        Writer(Guid.NewGuid()).ToldIn([OtherRow], began).Should().BeEmpty("it is another tenant's");

        other.Forget(Documents("b"), other.Begin());
        writer.ToldIn([OtherRow], began).Should().BeEmpty("its delete was sent");
    }

    [Fact]
    public void A_look_takes_only_what_another_write_noted_since_the_last_one()
    {
        var writer = Writer();
        var since = writer.Begin();
        writer.Note([Row]);
        writer.TakeMoved([Row], ref since).Should().BeEmpty("a write does not overlap itself");

        Writer().Note([Row, OtherRow]);

        writer.TakeMoved([Row], ref since).Should().Equal(Row);
        writer.TakeMoved([Row], ref since).Should().BeEmpty();
    }

    private OverlappingWrites Writer(Guid? tenant = null) => new(
        _recent, SettableTenantAccessor.Resolved(tenant ?? Tenant), NullLogger<OverlappingWrites>.Instance);

    private static HashSet<string> Documents(params string[] ids) => [.. ids];

    private static async Task<List<IReadOnlyCollection<Guid>>> CorrectedAsync(OverlappingWrites writer, params Guid[] rows)
    {
        var read = new List<IReadOnlyCollection<Guid>>();
        await writer.CorrectAsync(rows, moved =>
        {
            read.Add(moved);
            return Task.CompletedTask;
        });
        return read;
    }
}
