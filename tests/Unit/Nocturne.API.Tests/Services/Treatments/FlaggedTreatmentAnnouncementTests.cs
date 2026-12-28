using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>What alarm clients are sent, and v1 and v3 clients are served, of an uploaded treatment flagged as an announcement.</summary>
[Trait("Category", "Unit")]
public sealed class FlaggedTreatmentAnnouncementTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 3, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<NotificationBase> _sent = [];
    private readonly List<object> _created = [];
    private readonly AnnouncementRecordChangeSubscriber _announcer;
    private readonly TreatmentDecomposer _decomposer;
    private Func<Task>? _beforeBoluses;
    private Func<Task>? _afterBoluses;
    private readonly V4ToLegacyProjectionService _reads;

    public FlaggedTreatmentAnnouncementTests()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastTreatmentAnnouncementAsync(It.IsAny<NotificationBase>()))
            .Callback<NotificationBase>(_sent.Add).Returns(Task.CompletedTask);
        var foods = new Mock<ITreatmentFoodService>();
        foods.Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var time = new FakeTimeProvider(Now);
        var contexts = _db.CreateContext(TenantId).AsFactory();
        var linker = DeduplicationModules.Linker(contexts);
        var audit = new AuditContext();
        _announcer = new AnnouncementRecordChangeSubscriber(broadcast.Object, TestTenantCache.Create(), time);
        var changes = new Mock<IRecordChangePublisher>();
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Returns(async (RecordsChanged batch, CancellationToken ct) =>
            {
                _created.AddRange(batch.Changes.SelectMany(change => change.Created));
                await _announcer.OnChangedAsync(batch, ct);
                if (_afterBoluses is { } act && batch.Changes.Any(change => change.RecordType == typeof(Bolus) && change.HasRecords))
                    await act();
            });
        var boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes.Object);
        var carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes.Object);
        var checks = new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes.Object);
        var notes = new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes.Object);
        var events = new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes.Object);
        var tempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes.Object);
        var calculations = new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes.Object);
        var activations = new ProfileActivationRepository(contexts, audit, NullLogger<ProfileActivationRepository>.Instance, changes.Object);
        var spans = new StateSpanRepository(contexts, linker, audit, NullLogger<StateSpanRepository>.Instance, changes.Object);
        var stamper = new Mock<IPatientDeviceStamper>();
        stamper.Setup(s => s.StampAsync(It.IsAny<IReadOnlyList<IDeviceAttributed>>(), DeviceAttributionCategories.Bolus, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() => _beforeBoluses?.Invoke() ?? Task.CompletedTask);
        _decomposer = TreatmentDecomposerDoubles.Build(
            contexts, bolus: boluses, tempBasal: tempBasals, carbIntake: carbs, bgCheck: checks, note: notes, deviceEvent: events,
            bolusCalculation: calculations, stateSpans: new StateSpanService(spans, NullLogger<StateSpanService>.Instance),
            profileActivations: activations, foods: foods.Object, stamper: stamper.Object, audit: audit, time: time, changes: changes.Object);
        _reads = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: boluses, carbIntakes: carbs, bgChecks: checks, notes: notes, deviceEvents: events, tempBasals: tempBasals,
                bolusCalculations: calculations, profileActivations: activations),
            foods.Object, contexts, NullLogger<V4ToLegacyProjectionService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>The upload of each kind of treatment, less what <see cref="Upload"/> adds to it.</summary>
    public static TheoryData<string, string> Kinds => new()
    {
        { "Site Change", "" },
        { "Temporary Target", """ "targetTop": 120, "targetBottom": 100, "duration": 30, "units": "mg/dl" """ },
        { "Temporary Target Cancel", """ "duration": 0 """ },
        { "Temporary Override", """ "duration": 30, "reason": "Run" """ },
        { "Exercise", """ "duration": 30 """ },
        { "OpenAPS Offline", """ "duration": 30 """ },
        { "Profile Switch", """ "profile": "Day", "duration": 0 """ },
        { "Temp Basal", """ "absolute": 0.8, "duration": 30 """ },
        { "BG Check", """ "glucose": 320, "glucoseType": "Finger", "units": "mg/dl" """ },
        { "Correction Bolus", """ "insulin": 1.2 """ },
        { "Carb Correction", """ "carbs": 12 """ },
        { "Meal Bolus", """ "insulin": 1.2, "carbs": 12 """ },
        { "Meal Bolus", """ "insulin": 1.2 """ },
        { "Bolus Wizard", """ "insulin": 1.2, "carbs": 12, "bg": 120 """ },
        { "Bolus Wizard", """ "bg": 120 """ },
        { "Site Change", """ "insulin": 1.2, "carbs": 12 """ },
        { "Exercise", """ "duration": 30, "insulin": 1.2, "carbs": 12 """ },
        { "Caregiver Message", "" },
        { "Note", "" },
        { "Announcement", "" },
    };

    private static Treatment Upload(
        string eventType, string fields = "", string? notes = null, string id = "65f000000000000000000001", bool? flag = true,
        double minutesAgo = 1, string enteredBy = "Caregiver")
    {
        List<string> members =
        [
            $"\"_id\": \"{id}\"", $"\"eventType\": \"{eventType}\"", $"\"enteredBy\": \"{enteredBy}\"",
            $"\"created_at\": \"{Now.AddMinutes(-minutesAgo):yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\"",
        ];
        if (flag is { } value)
            members.Add($"\"isAnnouncement\": {(value ? "true" : "false")}");
        if (notes is not null)
            members.Add($"\"notes\": \"{notes}\"");
        if (fields.Length > 0)
            members.Add(fields);
        return JsonSerializer.Deserialize<Treatment>("{" + string.Join(", ", members) + "}")!;
    }

    private Task SendAsync(params Treatment[] treatments) => SendAsync(WriteOrigin.Live, treatments);

    private Task SendAsync(WriteOrigin origin, params Treatment[] treatments) => _decomposer.DecomposeBatchAsync(treatments, origin);

    private async Task<IReadOnlyList<Treatment>> ServedAsync() =>
        [.. await _reads.GetProjectedTreatmentsAtAsync([Now.AddMinutes(-1).ToUnixTimeMilliseconds()], CancellationToken.None)];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_flagged_treatment_of_any_type_is_sent_once_with_its_text(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields, "Pod expired"));
        await SendAsync(Upload(eventType, fields, "Pod expired"));

        _sent.Should().ContainSingle().Which.Should().BeEquivalentTo(new NotificationBase
        {
            Level = 0,
            Title = eventType,
            Message = "Pod expired",
            Group = "Announcement",
            Plugin = "treatmentnotify",
            IsAnnouncement = true,
            Timestamp = Now.AddMinutes(-1).ToUnixTimeMilliseconds(),
        });
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task One_without_text_is_sent_once_with_a_dot(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields));
        await SendAsync(Upload(eventType, fields));

        var sent = _sent.Should().ContainSingle().Subject;
        (sent.Title, sent.Message).Should().Be((eventType, "."));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task The_flag_is_served_back(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields));
        (await ServedAsync()).Where(t => t.EventType == eventType)
            .Should().ContainSingle("the treatment is served").Which.IsAnnouncement.Should().BeTrue();

        await SendAsync(Upload(eventType, fields, "Pod expired"));
        (await ServedAsync()).Where(t => t.EventType == eventType)
            .Should().ContainSingle("the treatment has its notes").Which.IsAnnouncement.Should().BeTrue();

        await SendAsync(Upload(eventType, fields, "Pod expired", flag: false));
        (await ServedAsync()).Where(t => t.EventType == eventType)
            .Should().ContainSingle("the flag was taken away").Which.IsAnnouncement.Should().Be(eventType == "Announcement");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task One_that_is_not_flagged_sends_nothing(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields, "Pod expired", flag: null));

        _sent.Should().HaveCount(eventType == "Announcement" ? 1 : 0, "the event type alone makes a treatment an announcement");
    }

    [Fact]
    public async Task A_treatment_that_was_not_flagged_is_served_without_the_field()
    {
        await SendAsync(Upload("Site Change", flag: null));

        (await ServedAsync()).Should().ContainSingle().Which.IsAnnouncement.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task One_that_is_old_or_of_a_loop_or_a_backfill_sends_nothing(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields, minutesAgo: 10, id: "65f000000000000000000001"));
        await SendAsync(Upload(eventType, fields, minutesAgo: 3, id: "65f000000000000000000002", enteredBy: "openaps://AndroidAPS"));
        await SendAsync(Upload(eventType, fields, minutesAgo: 2, id: "65f000000000000000000003", enteredBy: "loop://iPhone"));
        await SendAsync(WriteOrigin.Backfill, Upload(eventType, fields, id: "65f000000000000000000004"));

        _sent.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Text_or_a_flag_that_an_edit_adds_sends_nothing(string eventType, string fields)
    {
        // With neither text nor flag a type Nocturne does not know is not stored
        await SendAsync(Upload(
            eventType, fields, eventType == "Caregiver Message" ? "Pod" : null, flag: eventType == "Announcement" ? null : false));
        _sent.Clear();

        await SendAsync(Upload(eventType, fields, "Pod expired"));

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Correction Bolus", """ "insulin": 1.2 """)]
    [InlineData("BG Check", """ "glucose": 320, "glucoseType": "Finger" """)]
    [InlineData("Temp Basal", """ "absolute": 0.8, "duration": 30 """)]
    public async Task Text_added_to_one_that_was_sent_does_not_send_it_again(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields));
        await SendAsync(Upload(eventType, fields, "Pod expired"));

        _sent.Should().ContainSingle();
    }

    [Fact]
    public async Task One_whose_type_an_edit_changes_is_not_sent_again()
    {
        await SendAsync(Upload("Announcement", notes: "Pod expired"));
        await SendAsync(Upload("Site Change", notes: "Pod expired"));
        await SendAsync(Upload("Temporary Target", """ "targetTop": 120, "targetBottom": 100, "duration": 30 """, "Pod expired"));
        await SendAsync(Upload("Announcement", notes: "Pod expired"));

        _sent.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Site Change", "")]
    [InlineData("Correction Bolus", """ "insulin": 1.2 """)]
    [InlineData("Bolus Wizard", """ "insulin": 1.2, "bg": 120 """)]
    [InlineData("Meal Bolus", """ "insulin": 1.2, "carbs": 12, "notes": "Pod expired" """)]
    [InlineData("Temporary Target", """ "targetTop": 120, "targetBottom": 100, "duration": 30 """)]
    public async Task Another_sources_copy_sends_nothing(string eventType, string fields)
    {
        var first = Upload(eventType, fields);
        first.DataSource = DataSources.MyLifeConnector;
        var copy = Upload(eventType, fields, id: "65f000000000000000000002");
        copy.DataSource = DataSources.TidepoolConnector;

        await SendAsync(first);
        await SendAsync(copy);

        _sent.Should().ContainSingle();
    }

    [Fact]
    public async Task An_upload_that_stops_part_way_and_comes_again_is_sent_once_with_its_text()
    {
        _afterBoluses = () => throw new OperationCanceledException();
        var upload = () => SendAsync(Upload("Correction Bolus", """ "insulin": 1.2 """, "Pod expired"));

        await upload.Should().ThrowAsync<OperationCanceledException>();
        _afterBoluses = null;
        await upload();

        _sent.Should().ContainSingle().Which.Message.Should().Be("Pod expired");
        (await ServedAsync()).Should().ContainSingle().Which.Notes.Should().Be("Pod expired");
    }

    /// <summary>
    /// The write that finds nothing stored goes on after another has stored the same bolus, and stores the Note itself.
    /// </summary>
    [Fact]
    public async Task An_upload_that_comes_twice_at_once_is_sent_once()
    {
        var upload = () => SendAsync(Upload("Correction Bolus", """ "insulin": 1.2 """, "Pod expired"));
        _beforeBoluses = async () =>
        {
            _beforeBoluses = null;
            _afterBoluses = () => throw new OperationCanceledException();
            await upload.Should().ThrowAsync<OperationCanceledException>();
            _afterBoluses = null;
        };

        await upload();

        (await ServedAsync()).Should().ContainSingle().Which.Notes.Should().Be("Pod expired");
        _sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_version_of_a_treatment_that_is_not_stored_is_not_sent()
    {
        await SendAsync(Upload("Site Change", notes: "a"), Upload("Site Change", notes: "b", flag: false));
        _sent.Should().BeEmpty();

        await SendAsync(
            Upload("Site Change", notes: "a", id: "65f000000000000000000002"), Upload("Site Change", notes: "b", id: "65f000000000000000000002"));
        _sent.Should().ContainSingle().Which.Message.Should().Be("b");
    }

    [Theory]
    [InlineData(""" "insulin": 1.2, "carbs": 12, "preBolus": 15 """)]
    [InlineData(""" "carbs": 12, "preBolus": 15 """)]
    public async Task A_meal_whose_carbs_are_eaten_later_is_sent_as_it_came(string fields)
    {
        await SendAsync([.. PreBolusSplit.Split(Upload("Meal Bolus", fields, "Pod expired"), TreatmentDecomposer.NormalizeIdentity)]);

        var sent = _sent.Should().ContainSingle().Subject;
        (sent.Message, sent.Timestamp).Should().Be(("Pod expired", Now.AddMinutes(-1).ToUnixTimeMilliseconds()));
    }

    /// <summary>A follower copies the records of a treatment one by one, outside an upload.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task One_record_of_a_treatment_holds_the_flag(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields, eventType == "Site Change" ? null : "Pod expired"));
        var records = _created.ToList();
        _sent.Clear();

        await _announcer.OnChangedAsync(
            new RecordsChanged([.. records.Select(r => new RecordTypeChange(r.GetType(), WriteOrigin.Live, [r], [], []))]), default);

        var sent = _sent.Should().ContainSingle().Subject;
        (sent.Title, sent.Message).Should().Be((eventType, eventType == "Site Change" ? "." : "Pod expired"));
    }

    /// <summary>
    /// Text that somebody adds in the followed site moves the flag to a Note of its own, which the follower stores as a new record.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus", """ "insulin": 1.2 """)]
    [InlineData("Carb Correction", """ "carbs": 12 """)]
    [InlineData("Meal Bolus", """ "insulin": 1.2, "carbs": 12 """)]
    [InlineData("BG Check", """ "glucose": 320, "glucoseType": "Finger", "units": "mg/dl" """)]
    [InlineData("Temp Basal", """ "absolute": 0.8, "duration": 30 """)]
    public async Task Text_added_to_a_copy_that_was_sent_does_not_send_it_again(string eventType, string fields)
    {
        await SendAsync(Upload(eventType, fields));
        await CopyCreatedAsync();
        _sent.Should().ContainSingle();

        await SendAsync(Upload(eventType, fields, "Pod expired"));
        _created.Should().ContainSingle().Which.Should().BeOfType<Note>();
        await CopyCreatedAsync();
        _sent.Should().ContainSingle();

        await SendAsync(Upload(eventType, fields, "Pod expired", id: "65f000000000000000000002"));
        await CopyCreatedAsync();
        _sent.Should().HaveCount(2, "another treatment is sent");
    }

    /// <summary>A person can add flagged notes of their own to the group of a dose.</summary>
    [Theory]
    [InlineData(DataSources.NocturneRemoteConnector)]
    [InlineData(null)]
    public async Task Flagged_notes_of_one_group_are_each_sent(string? source)
    {
        var group = Guid.CreateVersion7();
        Note Of(string text, string eventType, double minutesAgo) => new()
        {
            Id = Guid.CreateVersion7(),
            CorrelationId = group,
            DataSource = source,
            IsAnnouncement = true,
            Text = text,
            EventType = eventType,
            Timestamp = Now.UtcDateTime.AddMinutes(-minutesAgo),
        };
        foreach (var note in new[] { Of("", "Correction Bolus", 3), Of("Give 10 g", "Announcement", 3), Of("Give 20 g", "Announcement", 3), Of("Call me", "Correction Bolus", 1) })
            await _announcer.OnChangedAsync(new RecordsChanged([new RecordTypeChange(typeof(Note), WriteOrigin.Live, [note], [], [])]), default);

        _sent.Select(n => n.Message).Should().Equal(".", "Give 10 g", "Give 20 g", "Call me");
    }

    /// <summary>Reports the records stored since the last call as a follower stores them, and nothing of the uploads themselves.</summary>
    private async Task CopyCreatedAsync()
    {
        var records = _created.ToList();
        foreach (var record in records.OfType<IV4Record>())
            record.DataSource = DataSources.NocturneRemoteConnector;
        _created.Clear();
        _sent.RemoveRange(_copiesSent, _sent.Count - _copiesSent);
        await _announcer.OnChangedAsync(
            new RecordsChanged([.. records.Select(r => new RecordTypeChange(r.GetType(), WriteOrigin.Live, [r], [], []))]), default);
        _copiesSent = _sent.Count;
    }

    private int _copiesSent;

    /// <summary>A switch reaches a follower as its DTO, not as its record.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_switch_is_served_with_its_flag_and_its_text(bool flag)
    {
        await SendAsync(Upload("Profile Switch", """ "profile": "Day", "duration": 0 """, "Sick day", flag: flag));

        var served = ProfileActivationDto.From(_created.OfType<ProfileActivation>().Single());
        (served.IsAnnouncement, served.Notes, served.EnteredBy).Should().Be((flag, "Sick day", "Caregiver"));
    }

    [Fact]
    public async Task Each_flagged_treatment_of_a_batch_is_sent()
    {
        await SendAsync(
            Upload("Site Change", minutesAgo: 3, id: "65f000000000000000000001"),
            Upload("Site Change", minutesAgo: 9, id: "65f000000000000000000002"),
            Upload("Meal Bolus", """ "insulin": 1.2, "carbs": 12 """, id: "65f000000000000000000003"));

        _sent.Select(n => (n.Title, n.Timestamp)).Should().BeEquivalentTo(
        [
            ("Site Change", Now.AddMinutes(-9).ToUnixTimeMilliseconds()),
            ("Site Change", Now.AddMinutes(-3).ToUnixTimeMilliseconds()),
            ("Meal Bolus", Now.AddMinutes(-1).ToUnixTimeMilliseconds()),
        ]);
    }
}
