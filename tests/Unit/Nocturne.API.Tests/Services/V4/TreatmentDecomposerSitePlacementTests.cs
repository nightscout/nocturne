using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The <c>location</c> and <c>arrow</c> AAPS sends on a "Site Change" or "Sensor Change", kept as the
/// event's <see cref="SitePlacement"/> by the decomposer and read back by the legacy projection. They
/// count in its upstream fingerprint only when it carries one, so the fingerprints stored rows keep of
/// treatments without them still match.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerSitePlacementTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string Id = "66f0a1b2c3d4e0f6a7b8c9d0";

    private static readonly DateTime At = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentService _service;
    private readonly TreatmentDecomposer _decomposer;
    private readonly DeviceEventRepository _deviceEvents;
    private readonly Mock<IDataEventSink<Treatment>> _events = new();

    public TreatmentDecomposerSitePlacementTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();

        var dedup = Mock.Of<IDuplicateLinker>();
        var audit = new AuditContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var deviceEvents = _deviceEvents = new DeviceEventRepository(contexts, dedup, audit, NullLogger<DeviceEventRepository>.Instance);
        var boluses = new BolusRepository(contexts, dedup, audit, NullLogger<BolusRepository>.Instance);
        var carbIntakes = new CarbIntakeRepository(contexts, dedup, audit, NullLogger<CarbIntakeRepository>.Instance);
        var bgChecks = new BGCheckRepository(contexts, dedup, audit, NullLogger<BGCheckRepository>.Instance);
        var notes = new NoteRepository(contexts, dedup, audit, NullLogger<NoteRepository>.Instance);
        var tempBasals = new TempBasalRepository(contexts, dedup, audit, NullLogger<TempBasalRepository>.Instance);
        var bolusCalculations = new BolusCalculationRepository(contexts, dedup, audit, NullLogger<BolusCalculationRepository>.Instance);
        var placements = new SitePlacementRepository(contexts);
        var foods = new Mock<ITreatmentFoodService>();
        foods
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _decomposer = TreatmentDecomposerDoubles.Build(
            _context.AsFactory(), bolus: boluses, tempBasal: tempBasals, carbIntake: carbIntakes, bgCheck: bgChecks,
            note: notes, deviceEvent: deviceEvents, bolusCalculation: bolusCalculations, foods: foods.Object, audit: audit,
            sitePlacements: placements);
        var repositories = TestLegacyRepositories.Of(
            boluses, carbIntakes, bgChecks, notes, deviceEvents, tempBasals, bolusCalculations,
            ProfileActivationTestDeps.Repository(_context), placements);
        var projection = new V4ToLegacyProjectionService(
            repositories, foods.Object, _context.AsFactory(), NullLogger<V4ToLegacyProjectionService>.Instance);
        var store = new TreatmentReadService(
            projection, _decomposer, repositories, Mock.Of<IStateSpanService>(), new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);
        _service = new TreatmentService(
            store, _decomposer, Mock.Of<ITreatmentCache>(), _events.Object,
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Treatment Change(
        string? location = "Front Left Lower Abdomen", string? arrow = "Up Left", string eventType = "Site Change",
        DateTime? at = null) =>
        JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["_id"] = Id,
            ["eventType"] = eventType,
            ["created_at"] = (at ?? At).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["enteredBy"] = "openaps://AAPS",
            ["location"] = location,
            ["arrow"] = arrow,
        }.Where(kv => kv.Value is not null).ToDictionary()))!;

    private Task UploadAsync(Treatment treatment) => _service.CreateTreatmentsAsync([treatment]);

    private async Task<Treatment> ServedAsync() =>
        (await _service.GetTreatmentsAsync(null, count: 10)).Should().ContainSingle().Subject;

    private async Task<List<SitePlacementEntity>> PlacementsAsync()
    {
        await using var db = _db.CreateContext();
        return await db.SitePlacements.IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    private async Task<DeviceEventEntity> DeviceEventAsync()
    {
        await using var db = _db.CreateContext();
        return await db.DeviceEvents.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task A_site_change_keeps_its_location_and_arrow_as_a_placement_of_its_event()
    {
        await UploadAsync(Change());

        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(("Front Left Lower Abdomen", "Up Left"));
        var deviceEvent = await DeviceEventAsync();
        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        placement.Should().Match<SitePlacementEntity>(p =>
            p.Kind == nameof(SitePlacementKind.InfusionSite)
            && p.BodySite == nameof(BodySite.FrontLeftLowerAbdomen)
            && p.Orientation == nameof(Orientation.UpLeft)
            && p.Timestamp == At
            && p.DeviceEventId == deviceEvent.Id
            && p.DeletedAt == null);
        (placement.DataSource, placement.Device, placement.App, placement.UtcOffset, placement.CorrelationId, placement.PatientDeviceId)
            .Should().Be((deviceEvent.DataSource, deviceEvent.Device, deviceEvent.App, deviceEvent.UtcOffset,
                deviceEvent.CorrelationId, deviceEvent.PatientDeviceId));
        placement.Device.Should().Be("openaps://AAPS");
    }

    [Fact]
    public async Task A_sensor_change_places_a_sensor()
    {
        await UploadAsync(Change("Back Right Upper Arm", "Center", "Sensor Change"));

        (await PlacementsAsync()).Should().ContainSingle().Which.Kind.Should().Be(nameof(SitePlacementKind.Sensor));
        (await ServedAsync()).Location.Should().Be("Back Right Upper Arm");
    }

    [Theory]
    [InlineData("Insulin Change")]
    [InlineData("Note")]
    public async Task No_other_treatment_places_anything(string eventType)
    {
        await UploadAsync(Change(eventType: eventType));

        (await PlacementsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_site_change_without_either_field_places_nothing_and_serves_neither()
    {
        await UploadAsync(Change(location: null, arrow: null));

        (await PlacementsAsync()).Should().BeEmpty();
        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task A_resend_of_the_same_placement_writes_nothing()
    {
        await UploadAsync(Change());
        var before = (await PlacementsAsync()).Single();

        await UploadAsync(Change());

        var after = (await PlacementsAsync()).Should().ContainSingle().Subject;
        (after.Id, after.SysUpdatedAt).Should().Be((before.Id, before.SysUpdatedAt));
    }

    [Fact]
    public async Task A_resend_with_a_new_location_moves_the_placement_and_keeps_its_arrow()
    {
        await UploadAsync(Change());
        var first = (await PlacementsAsync()).Single();

        await UploadAsync(Change("Side Left Upper Thigh", arrow: null));

        var moved = (await PlacementsAsync()).Should().ContainSingle().Subject;
        (moved.Id, moved.BodySite, moved.Orientation)
            .Should().Be((first.Id, nameof(BodySite.SideLeftUpperThigh), nameof(Orientation.UpLeft)));
        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(("Side Left Upper Thigh", "Up Left"));
    }

    [Fact]
    public async Task A_moved_event_moves_its_placement_unless_the_user_set_when_it_was_placed()
    {
        await UploadAsync(Change());
        var later = At.AddMinutes(30);

        await UploadAsync(Change(at: later));
        (await PlacementsAsync()).Single().Timestamp.Should().Be(later);

        await using (var db = _db.CreateContext())
        {
            var row = await db.SitePlacements.SingleAsync();
            (row.Timestamp, row.PlacedAtSetByUser) = (At, true);
            await db.SaveChangesAsync();
        }
        await UploadAsync(Change("Side Left Upper Thigh", at: later));

        var placement = (await PlacementsAsync()).Single();
        (placement.Timestamp, placement.BodySite).Should().Be((At, nameof(BodySite.SideLeftUpperThigh)));
    }

    [Fact]
    public async Task None_removes_a_placement_aaps_can_hold_and_echoes_for_one_it_cannot()
    {
        await UploadAsync(Change("Front Left Forearm"));
        await UploadAsync(Change("<none>", arrow: null));
        (await PlacementsAsync()).Single().DeletedAt.Should().BeNull();
        (await ServedAsync()).Location.Should().Be("Front Left Forearm");

        await UploadAsync(Change());
        await UploadAsync(Change("<none>", "<none>"));

        (await PlacementsAsync()).Single().DeletedAt.Should().NotBeNull();
        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task An_arrow_alone_updates_a_placement_and_places_nothing_without_one()
    {
        await UploadAsync(Change(location: null, arrow: "Up"));
        (await PlacementsAsync()).Should().BeEmpty();

        await UploadAsync(Change(arrow: "Up"));
        await UploadAsync(Change(location: null, arrow: "Down"));
        (await ServedAsync()).Arrow.Should().Be("Down");

        await UploadAsync(Change(location: null, arrow: "<none>"));
        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(("Front Left Lower Abdomen", (string?)null));
    }

    [Fact]
    public async Task An_unknown_location_and_arrow_are_kept_as_sent()
    {
        await UploadAsync(Change("Left Earlobe", "Sideways"));

        var placement = (await PlacementsAsync()).Single();
        (placement.BodySite, placement.RawBodySite, placement.Orientation, placement.RawOrientation)
            .Should().Be((nameof(BodySite.Other), "Left Earlobe", (string?)null, "Sideways"));
        var served = await ServedAsync();
        (served.Location, served.Arrow).Should().Be(("Left Earlobe", "Sideways"));
    }

    [Fact]
    public async Task A_resend_with_only_a_new_location_is_announced_as_one_update()
    {
        await UploadAsync(Change());
        _events.Invocations.Clear();

        await UploadAsync(Change("Side Left Upper Thigh", arrow: null));

        _events.Verify(e => e.OnUpdatedAsync(
            It.Is<Treatment>(t => t.Location == "Side Left Upper Thigh" && t.Arrow == "Up Left"),
            It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(created => created.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(updated => updated.Count == 1),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Count == 0),
            It.IsAny<CancellationToken>()), Times.Once);
        _events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_identical_resend_announces_nothing()
    {
        await UploadAsync(Change());
        _events.Invocations.Clear();

        await UploadAsync(Change());

        _events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_placement_only_change_reports_its_event_as_updated_not_unchanged()
    {
        await UploadAsync(Change());

        var result = await _decomposer.DecomposeBatchAsync([Change("Side Left Upper Thigh")], WriteOrigin.Live);

        result.UpdatedRecords.OfType<DeviceEvent>().Should().ContainSingle();
        result.UnchangedRecords.OfType<DeviceEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_number_is_read_as_its_text_and_an_object_as_missing()
    {
        await UploadAsync(JsonSerializer.Deserialize<Treatment>(
            $$$"""{"_id":"{{{Id}}}","eventType":"Site Change","created_at":"{{{At:yyyy-MM-ddTHH:mm:ss.fffZ}}}","location":7,"arrow":{"x":1}}""")!);

        var placement = (await PlacementsAsync()).Should().ContainSingle().Subject;
        (placement.BodySite, placement.RawBodySite, placement.Orientation, placement.RawOrientation)
            .Should().Be((nameof(BodySite.Other), "7", (string?)null, (string?)null));
    }

    [Fact]
    public async Task A_resend_that_removes_the_placement_is_announced_as_one_update()
    {
        await UploadAsync(Change());
        _events.Invocations.Clear();

        await UploadAsync(Change("<none>", "<none>"));

        _events.Verify(e => e.OnUpdatedAsync(
            It.Is<Treatment>(t => t.Location == null && t.Arrow == null), It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(created => created.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(updated => updated.Count == 1),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Count == 0),
            It.IsAny<CancellationToken>()), Times.Once);
        _events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_batch_that_sends_no_site_reads_and_writes_no_placement()
    {
        var placements = new Mock<ISitePlacementRepository>(MockBehavior.Strict);
        var decomposer = TreatmentDecomposerDoubles.Build(
            _context.AsFactory(), deviceEvent: _deviceEvents, sitePlacements: placements.Object);

        await decomposer.DecomposeBatchAsync([Change(location: null, arrow: null)], WriteOrigin.Live);

        placements.VerifyNoOtherCalls();
        (await DeviceEventAsync()).EventType.Should().Be(nameof(DeviceEventType.SiteChange));
    }

    private static Treatment Fingerprinted(string? location = null, string? arrow = null) => new()
    {
        EventType = "Site Change",
        Mills = 1_788_249_600_000,
        Notes = "new pod",
        EnteredBy = "openaps://AAPS",
        Location = location,
        Arrow = arrow,
    };

    [Fact]
    public void A_device_event_with_no_site_keeps_its_upstream_fingerprint() =>
        KeptFieldsFingerprint.Without(TreatmentDecomposer.UpstreamFingerprint(Fingerprinted()))
            .Should().Be("f807bc29dd09426aade245f10c3e674cbabace79243e517f04a7d69178453d76");

    [Theory]
    [InlineData("Front Left Lower Abdomen", null)]
    [InlineData(null, "Up")]
    [InlineData("Front Left Lower Abdomen", "Up")]
    public void A_site_changes_the_upstream_fingerprint(string? location, string? arrow) =>
        TreatmentDecomposer.UpstreamFingerprint(Fingerprinted(location, arrow))
            .Should().NotBe(TreatmentDecomposer.UpstreamFingerprint(Fingerprinted()));

    [Fact]
    public void A_location_and_an_arrow_count_apart_upstream() =>
        TreatmentDecomposer.UpstreamFingerprint(Fingerprinted("Up", null))
            .Should().NotBe(TreatmentDecomposer.UpstreamFingerprint(Fingerprinted(null, "Up")));

    [Fact]
    public async Task Only_the_site_change_of_a_batch_is_placed()
    {
        var insulinChange = Change(eventType: "Insulin Change");
        insulinChange.Id = "66f0a1b2c3d4e0f6a7b8c9d1";

        await _service.CreateTreatmentsAsync([insulinChange, Change()]);

        await using var db = _db.CreateContext();
        var deviceEvents = await db.DeviceEvents.AsNoTracking().ToListAsync();
        (await PlacementsAsync()).Should().ContainSingle().Which.DeviceEventId
            .Should().Be(deviceEvents.Single(e => e.EventType == nameof(DeviceEventType.SiteChange)).Id);
    }
}
