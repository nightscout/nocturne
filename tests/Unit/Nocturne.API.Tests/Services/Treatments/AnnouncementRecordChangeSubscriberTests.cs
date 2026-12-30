using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>What alarm clients are sent of the announcements that <see cref="NoteRepository"/> stores.</summary>
[Trait("Category", "Unit")]
public sealed class AnnouncementRecordChangeSubscriberTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Now = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<NotificationBase> _sent = [];
    private readonly NoteRepository _notes;

    public AnnouncementRecordChangeSubscriberTests()
    {
        _broadcast.Setup(b => b.BroadcastTreatmentAnnouncementAsync(It.IsAny<NotificationBase>()))
            .Callback<NotificationBase>(_sent.Add).Returns(Task.CompletedTask);
        var contexts = _db.CreateContext(TenantId).AsFactory();
        _notes = new NoteRepository(
            contexts, DeduplicationModules.Linker(contexts), new TestAuditActor(), NullLogger<NoteRepository>.Instance,
            new RecordChangePublisher(
                [new AnnouncementRecordChangeSubscriber(_broadcast.Object, TestTenantCache.Create(), new FakeTimeProvider(new DateTimeOffset(Now)))]));
    }

    public void Dispose() => _db.Dispose();

    private static Note Announcement(
        string text = "Pod expired", double minutesAgo = 1, string? legacyId = "a1", string? source = null,
        string? enteredBy = null) => new()
        {
            Timestamp = Now.AddMinutes(-minutesAgo),
            EventType = TreatmentTypes.Announcement,
            Text = text,
            IsAnnouncement = true,
            LegacyId = legacyId,
            DataSource = source,
            AdditionalProperties = enteredBy is null ? null : new() { [UploadedAppFields.EnteredByKey] = enteredBy },
        };

    [Fact]
    public async Task A_new_announcement_is_sent_as_nightscout_sends_it()
    {
        await _notes.CreateAsync(Announcement(), WriteOrigin.Live);

        _sent.Should().ContainSingle().Which.Should().BeEquivalentTo(new NotificationBase
        {
            Level = 0,
            Title = "Announcement",
            Message = "Pod expired",
            Group = "Announcement",
            Plugin = "treatmentnotify",
            IsAnnouncement = true,
            Timestamp = new DateTimeOffset(Now.AddMinutes(-1)).ToUnixTimeMilliseconds(),
        });
    }

    [Fact]
    public async Task An_announcement_without_text_still_has_a_message()
    {
        await _notes.CreateAsync(Announcement(text: ""), WriteOrigin.Live);

        _sent.Should().ContainSingle().Which.Message.Should().Be(".");
    }

    [Fact]
    public async Task An_announcement_of_another_event_type_is_titled_by_it()
    {
        var note = Announcement();
        note.EventType = "Caregiver Message";

        await _notes.CreateAsync(note, WriteOrigin.Live);

        _sent.Should().ContainSingle().Which.Title.Should().Be("Caregiver Message");
    }

    [Fact]
    public async Task Each_announcement_of_a_bulk_write_is_sent_oldest_first()
    {
        await _notes.BulkCreateAsync(
            [Announcement("second", 1, "a2"), Announcement("first", 5, "a1")], WriteOrigin.Live);

        _sent.Select(n => n.Message).Should().Equal("first", "second");
    }

    [Theory]
    [InlineData(9.9, true)]
    [InlineData(10, false)]
    [InlineData(-5, true)]
    [InlineData(-5.1, false)]
    public async Task Only_a_recent_announcement_is_sent(double minutesAgo, bool sent)
    {
        await _notes.CreateAsync(Announcement(minutesAgo: minutesAgo), WriteOrigin.Live);

        _sent.Should().HaveCount(sent ? 1 : 0);
    }

    [Fact]
    public async Task A_backfill_sends_nothing()
    {
        await _notes.CreateAsync(Announcement(), WriteOrigin.Backfill);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_note_that_is_no_announcement_sends_nothing()
    {
        var note = Announcement();
        note.IsAnnouncement = false;

        await _notes.CreateAsync(note, WriteOrigin.Live);

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("openaps://AndroidAPS", false)]
    [InlineData("loop://iPhone", false)]
    [InlineData("Caregiver", true)]
    public async Task An_announcement_a_loop_entered_is_not_sent(string enteredBy, bool sent)
    {
        await _notes.CreateAsync(Announcement(enteredBy: enteredBy), WriteOrigin.Live);

        _sent.Should().HaveCount(sent ? 1 : 0);
    }

    [Fact]
    public async Task An_edit_sends_nothing()
    {
        var stored = await _notes.CreateAsync(Announcement(), WriteOrigin.Live);
        _sent.Clear();

        stored.Text = "Pod expired, new one on";
        await _notes.UpdateAsync(stored.Id, stored, WriteOrigin.Live);

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_sources_copy_sends_nothing(bool bulk)
    {
        await _notes.CreateAsync(Announcement(source: DataSources.MyLifeConnector), WriteOrigin.Live);
        _sent.Clear();

        var copy = Announcement(legacyId: "b1", source: DataSources.TidepoolConnector);
        if (bulk)
            await _notes.BulkCreateAsync([copy], WriteOrigin.Live);
        else
            await _notes.CreateAsync(copy, WriteOrigin.Live);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_copy_shown_in_place_of_the_one_sent_sends_nothing()
    {
        await _notes.CreateAsync(Announcement(source: DataSources.TidepoolConnector), WriteOrigin.Live);
        _sent.Should().ContainSingle();

        await _notes.CreateAsync(Announcement(legacyId: "b1", source: DataSources.MyLifeConnector), WriteOrigin.Live);

        _sent.Should().ContainSingle("the relay's copy was announced already");
    }

    [Fact]
    public async Task An_announcement_two_sources_report_in_one_write_is_sent_once()
    {
        await _notes.BulkCreateAsync(
            [
                Announcement(source: DataSources.MyLifeConnector),
                Announcement(legacyId: "b1", source: DataSources.TidepoolConnector),
            ],
            WriteOrigin.Live);

        _sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_restored_announcement_is_not_sent_again()
    {
        var stored = await _notes.CreateAsync(Announcement(), WriteOrigin.Live);
        await _notes.DeleteAsync(stored.Id, WriteOrigin.Live);
        _sent.Clear();

        await _notes.RestoreAsync(stored.Id, WriteOrigin.Live);

        _sent.Should().BeEmpty();
    }
}
