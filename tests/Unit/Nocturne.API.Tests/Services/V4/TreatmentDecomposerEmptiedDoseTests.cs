using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The Nightscout connector reads a pulled bolus's insulin from <c>insulin</c> alone, so a dose it pulls with
/// no insulin and no carbs holds nothing. An upstream edit that leaves a bolus write-back sent so removes it, as
/// the system; the same document pulled first, or as a copy of a record Nocturne did not send, stores nothing
/// and removes nothing. An upload that is not a pull keeps the dose it was sent.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerEmptiedDoseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000e6");
    private const long At = 1_780_000_000_000;
    private const string Key = "65a1b2c3d4e5f60718293a4b";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;

    public TreatmentDecomposerEmptiedDoseTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private TreatmentDecomposer Decomposer() =>
        TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), new AuditContext());

    private static Treatment Dose(string eventType, double? insulin, double? carbs = null) => new()
    {
        Id = Key,
        UpstreamIdentifier = Key,
        EventType = eventType,
        Mills = At,
        Insulin = insulin,
        Carbs = carbs,
        DataSource = DataSources.NightscoutConnector,
    };

    private async Task SeedBolusAsync(string dataSource, bool writtenLive, string? sent)
    {
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Insulin = 2,
            DataSource = dataSource,
            WrittenLive = writtenLive,
            WriteBackSentFingerprint = sent,
            CorrelationId = Guid.CreateVersion7(),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static string SentOnce() =>
        WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(Dose("Correction Bolus", 2))], DateTimeOffset.UtcNow);

    private async Task PullAsync(Treatment treatment)
    {
        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([treatment], WriteOrigin.Live);
    }

    private Task<List<BolusEntity>> AllBolusesAsync() =>
        _context.Boluses.IgnoreQueryFilters().AsNoTracking().Where(b => b.LegacyId == Key).ToListAsync();

    [Fact]
    public async Task An_upstream_edit_that_removes_a_sent_boluss_insulin_deletes_the_bolus()
    {
        await SeedBolusAsync("aaps", writtenLive: true, SentOnce());

        await PullAsync(Dose("Correction Bolus", insulin: null));

        (await AllBolusesAsync()).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    /// <summary>The delete is the system's, so a later copy that carries a dose again stores it.</summary>
    [Fact]
    public async Task A_bolus_an_emptied_edit_deleted_is_stored_again_by_a_later_copy_with_a_dose()
    {
        await SeedBolusAsync("aaps", writtenLive: true, SentOnce());
        await PullAsync(Dose("Correction Bolus", insulin: null));

        await PullAsync(Dose("Correction Bolus", insulin: 3));

        (await _context.Boluses.AsNoTracking().SingleAsync(b => b.LegacyId == Key)).Insulin.Should().Be(3);
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    public async Task The_same_document_on_a_first_pull_stores_nothing(string eventType)
    {
        await PullAsync(Dose(eventType, insulin: null));

        (await AllBolusesAsync()).Should().BeEmpty();
        (await _context.CarbIntakes.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    /// <summary>A pulled dose that names a zero is not empty, and stores what it names as an upload does.</summary>
    [Theory]
    [InlineData("Correction Bolus", 0d, null, true, false)]
    [InlineData("Correction Bolus", null, 0d, true, false)]
    [InlineData("Meal Bolus", 0d, null, true, true)]
    public async Task A_pulled_dose_that_names_a_zero_is_stored(string eventType, double? insulin, double? carbs, bool bolus, bool carbIntake)
    {
        await PullAsync(Dose(eventType, insulin, carbs));

        (await _context.Boluses.CountAsync()).Should().Be(bolus ? 1 : 0);
        (await _context.CarbIntakes.CountAsync()).Should().Be(carbIntake ? 1 : 0);
    }

    [Fact]
    public async Task A_copy_that_empties_a_bolus_nocturne_did_not_send_leaves_it()
    {
        await SeedBolusAsync(DataSources.NightscoutConnector, writtenLive: true, sent: null);

        await PullAsync(Dose("Correction Bolus", insulin: null));

        (await AllBolusesAsync()).Should().ContainSingle().Which.Should().Match<BolusEntity>(b => b.DeletedAt == null && b.Insulin == 2);
    }

    [Fact]
    public async Task An_upstream_edit_that_removes_a_sent_meals_insulin_and_carbs_deletes_both()
    {
        var meal = Dose("Meal Bolus", 2, carbs: 30);
        await SeedBolusAsync("aaps", writtenLive: true,
            WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(meal)], DateTimeOffset.UtcNow));
        var correlation = (await _context.Boluses.AsNoTracking().SingleAsync()).CorrelationId;
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Carbs = 30,
            DataSource = "aaps",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            CorrelationId = correlation,
            WrittenLive = true,
            WriteBackSentFingerprint = WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(meal)], DateTimeOffset.UtcNow),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await PullAsync(Dose("Meal Bolus", insulin: null));

        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("Correction Bolus", true, false)]
    [InlineData("Meal Bolus", true, true)]
    public async Task An_upload_of_a_dose_with_neither_keeps_what_it_was_sent_as(string eventType, bool bolus, bool carbs)
    {
        await Decomposer().DecomposeBatchAsync([Dose(eventType, insulin: null)], WriteOrigin.Live);

        (await _context.Boluses.CountAsync()).Should().Be(bolus ? 1 : 0);
        (await _context.CarbIntakes.CountAsync()).Should().Be(carbs ? 1 : 0);
    }

    /// <summary>
    /// The recent path decomposes again only what may be written: an emptied edit is, to remove its record; the
    /// same document first pulled is not.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task The_recent_path_selects_an_emptied_dose_only_as_an_upstream_edit(bool sent, int selected)
    {
        if (sent)
            await SeedBolusAsync("aaps", writtenLive: true, SentOnce());

        TreatmentRepublish republish;
        using (NightscoutPull.Begin())
            republish = await Decomposer().SelectForRepublishAsync(DataSources.NightscoutConnector, [Dose("Correction Bolus", insulin: null)]);

        republish.Decompose.Should().HaveCount(selected);
    }
}
