using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A create that sends the id reads serve a stored override or temporary target under, with
/// <c>isValid: false</c>, names that span: it deletes the span rather than leaving
/// it live.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentCreateSpanServedIdInvalidTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly AuditContext _audit = new();
    private readonly IDuplicateLinker _dedup = Mock.Of<IDuplicateLinker>();
    private readonly StateSpanService _spans;
    private readonly TreatmentReadService _service;
    private readonly Nocturne.API.Services.V4.TreatmentDecomposer _decomposer;

    public TreatmentCreateSpanServedIdInvalidTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
        _spans = new StateSpanService(
            new StateSpanRepository(_factory, _dedup, _audit, NullLogger<StateSpanRepository>.Instance),
            NullLogger<StateSpanService>.Instance);
        _decomposer = TreatmentDecomposerDoubles.Stored(_factory, _dedup, _audit, stateSpans: _spans);

        var boluses = Keyed<IBolusRepository, Nocturne.Core.Models.V4.Bolus>();
        var carbs = Keyed<ICarbIntakeRepository, Nocturne.Core.Models.V4.CarbIntake>();
        var tempBasals = Keyed<ITempBasalRepository, Nocturne.Core.Models.V4.TempBasal>();
        var bgChecks = Keyed<IBGCheckRepository, Nocturne.Core.Models.V4.BGCheck>();
        var notes = Keyed<INoteRepository, Nocturne.Core.Models.V4.Note>();
        var deviceEvents = Keyed<IDeviceEventRepository, Nocturne.Core.Models.V4.DeviceEvent>();
        var calculations = Keyed<IBolusCalculationRepository, Nocturne.Core.Models.V4.BolusCalculation>();
        var foods = new Mock<ITreatmentFoodService>();
        foods
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: boluses.Object,
                carbIntakes: carbs.Object,
                bgChecks: bgChecks.Object,
                notes: notes.Object,
                deviceEvents: deviceEvents.Object,
                tempBasals: tempBasals.Object,
                bolusCalculations: calculations.Object),
            foods.Object,
            _factory,
            NullLogger<V4ToLegacyProjectionService>.Instance);
        _service = new TreatmentReadService(
            projection,
            _decomposer,
            TestLegacyRepositories.Of(
                tempBasals: tempBasals.Object,
                boluses: boluses.Object,
                carbIntakes: carbs.Object,
                bgChecks: bgChecks.Object,
                notes: notes.Object,
                deviceEvents: deviceEvents.Object,
                bolusCalculations: calculations.Object,
                profileActivations: new Mock<IProfileActivationRepository>().AnswersServedIdsPerKey<IProfileActivationRepository, Nocturne.Core.Models.V4.ProfileActivation>().Object),
            _spans,
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("Temporary Override")]
    [InlineData("Temporary Target")]
    public async Task An_invalid_upload_under_the_served_id_of_a_span_with_a_synthetic_key_deletes_the_span(string eventType)
    {
        await _decomposer.DecomposeOneAsync(Valid(eventType), WriteOrigin.Live);
        var span = await _context.StateSpans.AsNoTracking().SingleAsync();
        span.LegacyId.Should().StartWith(TreatmentClientId.SyntheticIdPrefix);

        var invalid = Valid(eventType);
        invalid.Id = MongoObjectId.FromGuid(span.Id);
        invalid.IsValid = false;
        await _service.CreateAsync([invalid], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().ToListAsync()).Should().BeEmpty(
            "the upload names the stored span, so it deletes it");
    }

    private static Treatment Valid(string eventType) => eventType == "Temporary Target"
        ? new Treatment { EventType = eventType, Mills = At, Reason = "Running", TargetTop = 140, TargetBottom = 140, Units = "mg/dl", EnteredBy = "Loop" }
        : new Treatment { EventType = eventType, Mills = At, Reason = "Running", InsulinNeedsScaleFactor = 0.8, EnteredBy = "Loop" };

    private static Mock<TRepository> Keyed<TRepository, TRecord>()
        where TRepository : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, Nocturne.Core.Models.V4.IV4Record =>
        new Mock<TRepository>().AnswersServedIdsPerKey<TRepository, TRecord>();
}
