using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// The service's own logic: which reads feed the episodes, and how the finger sticks are gathered.
/// The episodes themselves are covered by <c>ErroneousReadingEpisodesTests</c>.
/// </summary>
public class ErroneousReadingsServiceTests
{
    private static readonly DateTime From = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(1);
    private static readonly DateTime Onset = From.AddHours(14);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IStateSpanService> _spans = new();
    private readonly Mock<INoteRepository> _notes = new();
    private readonly Mock<IMeterGlucoseRepository> _meters = new();
    private readonly Mock<IBGCheckRepository> _checks = new();
    private readonly Mock<ITherapySettingsResolver> _therapy = new();

    public ErroneousReadingsServiceTests()
    {
        _spans.Setup(s => s.GetStateSpansAsync(
                It.IsAny<StateSpanCategory?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _notes.Setup(n => n.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    private ErroneousReadingsService Service(TimeProvider? time = null) =>
        new(_glucose.Object, _spans.Object, _notes.Object, _meters.Object, _checks.Object,
            new TenantClockResolver(_therapy.Object, new CategoryReadContext(), new ShareClockDouble(_therapy.Object),
                NullLogger<TenantClockResolver>.Instance),
            time ?? TimeProvider.System);

    [Fact]
    public async Task AnEpisode_CarriesEachFingerStickOnce_AndNotASensorCheck()
    {
        SetupCanonical(Invalid(0, 50), Invalid(5, 48), Invalid(10, 52));
        _meters.Setup(m => m.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MeterGlucose { Timestamp = Onset.AddMinutes(5), Mgdl = 110 }]);
        _checks.Setup(c => c.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new BGCheck { Timestamp = Onset.AddMinutes(5), Glucose = 110, GlucoseType = GlucoseType.Finger },
                new BGCheck { Timestamp = Onset.AddMinutes(10), Glucose = 52, GlucoseType = GlucoseType.Sensor },
            ]);

        var report = await Service().GetAsync(From, To, Everything);

        report.Days.Should().ContainSingle().Which.Episodes.Should().ContainSingle()
            .Which.MeterReadings.Should().ContainSingle().Which.Mgdl.Should().Be(110);
    }

    [Fact]
    public async Task AFingerStickWithoutAValue_IsNotAReadingOfZero_AndDoesNotHideOneThatHasAValue()
    {
        SetupCanonical(Invalid(0, 50), Invalid(5, 48), Invalid(10, 52));
        _meters.Setup(m => m.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MeterGlucose { Timestamp = Onset.AddMinutes(5), Mgdl = 0 }]);
        _checks.Setup(c => c.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new BGCheck { Timestamp = Onset.AddMinutes(5), Glucose = 110, GlucoseType = GlucoseType.Finger },
                new BGCheck { Timestamp = Onset.AddMinutes(8), Glucose = 0, GlucoseType = GlucoseType.Finger },
            ]);

        var report = await Service().GetAsync(From, To, Everything);

        report.Days.Single().Episodes.Single().MeterReadings.Select(m => m.Mgdl).Should().Equal(110);
    }

    [Fact]
    public async Task TheDays_AreCutInThePatientsZone()
    {
        _therapy.Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync("Pacific/Auckland");
        SetupCanonical(Invalid(0, 50), Invalid(5, 48));
        _meters.Setup(m => m.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _checks.Setup(c => c.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var report = await Service().GetAsync(From, To, Everything);

        // 14:00 UTC on 2 March is 03:00 on 3 March in Auckland (UTC+13).
        report.Days.Should().ContainSingle().Which.Date.Should().Be("2026-03-03");
    }

    [Fact]
    public async Task ADayWithNoDate_IsTodayInThePatientsZone()
    {
        _therapy.Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync("Pacific/Auckland");
        // 12:00 UTC on 2 March is 01:00 on 3 March in Auckland (UTC+13).
        var now = new FakeTimeProvider(new DateTimeOffset(From.AddHours(12)));

        var day = await Service(now).GetDayAsync(null, Everything);

        day.Date.Should().Be("2026-03-03");
        day.Episodes.Should().BeEmpty();
    }

    [Fact]
    public async Task ANamedDay_IsThatDay_WithItsEpisodes()
    {
        SetupCanonical(Invalid(0, 50), Invalid(5, 48));
        _meters.Setup(m => m.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _checks.Setup(c => c.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var later = new FakeTimeProvider(new DateTimeOffset(From.AddDays(30)));

        var day = await Service(later).GetDayAsync(DateOnly.FromDateTime(From), Everything);

        day.Date.Should().Be("2026-03-02");
        day.Episodes.Should().ContainSingle();
    }

    [Fact]
    public async Task ACallerWithoutGlucose_GetsOnlyTheNotes_AndNoGlucoseIsRead()
    {
        _notes.Setup(n => n.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Note { Timestamp = Onset, Text = "CGM: Sensor error", Device = "Trio" }]);

        var report = await Service().GetAsync(From, To, new ErroneousReadingsCategories(Glucose: false, Notes: true));

        report.Days.Should().ContainSingle().Which.Episodes.Should().ContainSingle()
            .Which.Kind.Should().Be(ErroneousEpisodeKind.Note);
        report.ReadingsIncluded.Should().BeFalse();
        report.NotesIncluded.Should().BeTrue();
        _glucose.VerifyNoOtherCalls();
        _meters.VerifyNoOtherCalls();
        _checks.VerifyNoOtherCalls();
        _spans.Verify(s => s.GetStateSpansAsync(
            It.IsAny<StateSpanCategory?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACallerWithoutTreatments_GetsNoNoteEpisode()
    {
        SetupCanonical();
        _meters.Setup(m => m.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _checks.Setup(c => c.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var report = await Service().GetAsync(From, To, new ErroneousReadingsCategories(Glucose: true, Notes: false));

        report.Days.Should().BeEmpty();
        report.ReadingsIncluded.Should().BeTrue();
        report.NotesIncluded.Should().BeFalse();
        _notes.Verify(n => n.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Every_open_exclusion_is_listed_whatever_the_window_with_its_state_when_that_is_known()
    {
        SetupCanonical();
        var start = From.AddDays(-90);
        StateSpan Open(string id, string state, string? source = null) => new()
        {
            Id = id,
            Category = StateSpanCategory.DataExclusion,
            State = state,
            StartTimestamp = start,
            Source = source,
        };
        _spans.Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.DataExclusion, null, null, null, null, true, int.MaxValue, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                Open("mark", nameof(DataExclusionState.UserMarked)),
                Open("error", nameof(DataExclusionState.SensorError), DataSources.NocturneRemoteConnector),
                Open("low", nameof(DataExclusionState.CompressionLow)),
                Open("text", "SomethingElse"),
                Open("number", "7"),
            ]);

        var report = await Service().GetAsync(From, To, Everything);

        report.OpenExclusions.Select(o => (o.Id, o.State, o.CopiedFromRemote)).Should().Equal(
            ("mark", DataExclusionState.UserMarked, false),
            ("error", DataExclusionState.SensorError, true),
            ("low", DataExclusionState.CompressionLow, false),
            ("text", null, false),
            ("number", null, false));
        report.OpenExclusions.Should().OnlyContain(o => o.StartMills == new DateTimeOffset(start).ToUnixTimeMilliseconds());
        report.Days.Should().BeEmpty("the window holds none of them");
    }

    private static readonly ErroneousReadingsCategories Everything = new(Glucose: true, Notes: true);

    private void SetupCanonical(params SensorGlucose[] readings) =>
        _glucose.Setup(g => g.GetAsync(
                From, To, null, null, It.IsAny<int>(), It.IsAny<int>(), false,
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync(readings);

    private static SensorGlucose Invalid(int minute, double mgdl) => new()
    {
        Timestamp = Onset.AddMinutes(minute),
        Mgdl = mgdl,
        Quality = SensorGlucoseQuality.Invalid,
    };
}
