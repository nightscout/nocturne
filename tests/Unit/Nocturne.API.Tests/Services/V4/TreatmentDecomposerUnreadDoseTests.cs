using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A document read from Nightscout with a dose that is there and cannot be read (<see cref="Treatment.UnreadDoses"/>)
/// leaves what is stored of that dose exactly as it is, and stores nothing in place of one never stored. Its other
/// parts follow the document, and a dose the document leaves out is still removed.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerUnreadDoseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000e7");
    private const string Source = DataSources.NightscoutConnector;
    private const long At = 1_780_000_000_000;
    private const long Later = At + 600_000;
    private const string Key = "65a1b2c3d4e5f60718293a4c";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;

    public TreatmentDecomposerUnreadDoseTests()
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

    private static Treatment Document(
        string eventType, double? insulin = null, double? carbs = null, UnreadDoses unread = UnreadDoses.None, long at = At,
        string? notes = null) => new()
        {
            Id = Key,
            UpstreamIdentifier = Key,
            EventType = eventType,
            Mills = at,
            Insulin = insulin,
            Carbs = carbs,
            Notes = notes,
            UnreadDoses = unread,
            DataSource = Source,
        };

    private static Treatment TempBasal(double? absolute, UnreadDoses unread = UnreadDoses.None)
    {
        var temp = Document("Temp Basal", unread: unread);
        temp.Absolute = absolute;
        temp.Duration = 30;
        return temp;
    }

    /// <summary>Writes a document as the pull's publish does, its rows stamped with its fingerprint.</summary>
    private Task PullAsync(Treatment document) => PullAsync(document, Decomposer());

    private async Task PullAsync(Treatment document, TreatmentDecomposer decomposer)
    {
        _context.ChangeTracker.Clear();
        using (NightscoutPull.Begin())
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>
        {
            [(Source, Key)] = TreatmentDecomposer.UpstreamFingerprint(document),
        }))
            await decomposer.DecomposeBatchAsync([document], WriteOrigin.Live);
        _context.ChangeTracker.Clear();
    }

    private async Task<TreatmentDecomposition> ImportAsync(Treatment document)
    {
        _context.ChangeTracker.Clear();
        using (NightscoutImport.Begin())
            return await Decomposer().DecomposeBatchAsync([document], WriteOrigin.Backfill);
    }

    private async Task<int> SelectedAsync(Treatment document)
    {
        using (NightscoutPull.Begin())
            return (await Decomposer().SelectForRepublishAsync(Source, [document])).Count;
    }

    private static DateTime Time(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private Task<List<BolusEntity>> BolusesAsync() => _context.Boluses.AsNoTracking().ToListAsync();

    private Task<List<CarbIntakeEntity>> CarbsAsync() => _context.CarbIntakes.AsNoTracking().ToListAsync();

    private Task<List<TempBasalEntity>> TempBasalsAsync() => _context.TempBasals.AsNoTracking().ToListAsync();

    [Fact]
    public async Task Unread_insulin_leaves_the_bolus_as_it_is_and_the_carbs_follow_the_document()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        var before = (await BolusesAsync()).Single();

        await PullAsync(Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, at: Later));

        var bolus = (await BolusesAsync()).Should().ContainSingle().Subject;
        (bolus.Id, bolus.Insulin, bolus.Timestamp, bolus.DataSource).Should().Be((before.Id, 2d, before.Timestamp, before.DataSource));
        var carbs = (await CarbsAsync()).Should().ContainSingle().Subject;
        (carbs.Carbs, carbs.Timestamp).Should().Be((45d, Time(Later)));
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Note")]
    public async Task Unread_carbs_leave_the_stored_carbs_as_they_are_and_the_bolus_follows_the_document(string eventType)
    {
        await PullAsync(Document(eventType, insulin: 2, carbs: 30, notes: "Synthetic note"));
        var before = (await CarbsAsync()).Single();

        await PullAsync(Document(eventType, insulin: 3, unread: UnreadDoses.Carbs, at: Later, notes: "Synthetic note"));

        var carbs = (await CarbsAsync()).Should().ContainSingle().Subject;
        (carbs.Id, carbs.Carbs, carbs.Timestamp).Should().Be((before.Id, 30d, before.Timestamp));
        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(3);
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    public async Task Unread_insulin_beside_zero_carbs_puts_no_zero_over_the_bolus(string eventType)
    {
        await PullAsync(Document(eventType, insulin: 2));

        await PullAsync(Document(eventType, carbs: 0, unread: UnreadDoses.Insulin));

        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2);
    }

    [Fact]
    public async Task Unread_carbs_of_a_carb_correction_put_no_zero_over_the_stored_carbs()
    {
        await PullAsync(Document("Carb Correction", carbs: 30));

        await PullAsync(Document("Carb Correction", unread: UnreadDoses.Carbs));

        (await CarbsAsync()).Should().ContainSingle().Which.Carbs.Should().Be(30);
    }

    [Fact]
    public async Task An_unread_rate_leaves_the_temp_basal_as_it_is()
    {
        await PullAsync(TempBasal(0.8));

        await PullAsync(TempBasal(null, UnreadDoses.Rate));

        (await TempBasalsAsync()).Should().ContainSingle().Which.Rate.Should().Be(0.8);
    }

    [Fact]
    public async Task An_unread_percent_leaves_the_temp_basal_as_it_is()
    {
        var percent = TempBasal(null);
        percent.Percent = -50;
        await PullAsync(percent);

        await PullAsync(TempBasal(null, UnreadDoses.Rate));

        (await TempBasalsAsync()).Should().ContainSingle().Which.Percent.Should().Be(-50);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Synthetic note")]
    public async Task A_temp_basal_changed_to_a_bolus_with_unread_insulin_stays_until_the_insulin_can_be_read(string? notes)
    {
        await PullAsync(TempBasal(0.8));
        var unread = () => Document("Correction Bolus", unread: UnreadDoses.Insulin, notes: notes);
        (await SelectedAsync(unread())).Should().Be(1);
        await PullAsync(unread());

        (await TempBasalsAsync()).Should().ContainSingle().Which.Rate.Should().Be(0.8);
        (await BolusesAsync()).Should().BeEmpty();
        (await SelectedAsync(unread())).Should().Be(0);

        var corrected = () => Document("Correction Bolus", insulin: 2.5, notes: notes);
        (await SelectedAsync(corrected())).Should().Be(1);
        await PullAsync(corrected());

        (await TempBasalsAsync()).Should().BeEmpty();
        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2.5);
    }

    [Fact]
    public async Task A_bolus_changed_to_a_temp_basal_with_an_unread_rate_stays()
    {
        await PullAsync(Document("Correction Bolus", insulin: 2));
        var unread = () => TempBasal(null, UnreadDoses.Rate);

        (await SelectedAsync(unread())).Should().Be(0);
        await PullAsync(unread());

        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2);
        (await TempBasalsAsync()).Should().BeEmpty();
    }

    /// <summary>The batch leaves what its two versions would leave, uploaded one after the other.</summary>
    [Fact]
    public async Task A_bolus_uploaded_over_a_temp_basal_is_refused_after_a_version_with_unread_insulin_too()
    {
        await PullAsync(TempBasal(0.8));

        await Decomposer().DecomposeBatchAsync(
            [Document("Correction Bolus", unread: UnreadDoses.Insulin), Document("Correction Bolus", insulin: 1)],
            WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await TempBasalsAsync()).Should().ContainSingle().Which.Rate.Should().Be(0.8);
        (await BolusesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_bolus_pulled_straight_over_a_temp_basal_is_refused()
    {
        await PullAsync(TempBasal(0.8));

        await PullAsync(Document("Correction Bolus", insulin: 2.5));

        (await TempBasalsAsync()).Should().ContainSingle().Which.Rate.Should().Be(0.8);
        (await BolusesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_wizards_calculation_keeps_its_carbs_while_the_documents_cannot_be_read()
    {
        await PullAsync(Document("Bolus Wizard", insulin: 2, carbs: 30));

        await PullAsync(Document("Bolus Wizard", insulin: 3, unread: UnreadDoses.Carbs));

        (await _context.BolusCalculations.AsNoTracking().SingleAsync()).CarbInput.Should().Be(30);
    }

    [Fact]
    public async Task A_dose_the_document_leaves_out_is_removed()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));

        await PullAsync(Document("Meal Bolus", carbs: 30));

        (await BolusesAsync()).Should().BeEmpty();
        (await CarbsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Carbs_the_document_leaves_out_are_removed_beside_unread_insulin_and_then_nothing_is_left_to_write()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        var edited = () => Document("Meal Bolus", unread: UnreadDoses.Insulin);
        (await SelectedAsync(edited())).Should().Be(1);

        await PullAsync(edited());

        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2);
        (await CarbsAsync()).Should().BeEmpty();
        (await SelectedAsync(edited())).Should().Be(0);
    }

    public static TheoryData<string, double?, string?> OnePart => new()
    {
        { "Carb Correction", 30, null },
        { "Note", null, "Synthetic note" },
    };

    /// <summary>The one row stored is not of the unread dose, so it is one the document leaves out.</summary>
    [Theory]
    [MemberData(nameof(OnePart))]
    public async Task The_only_part_stored_is_removed_when_the_document_becomes_unread_insulin(
        string eventType, double? carbs, string? notes)
    {
        await PullAsync(Document(eventType, carbs: carbs, notes: notes));
        var edited = () => Document("Correction Bolus", unread: UnreadDoses.Insulin);
        (await SelectedAsync(edited())).Should().Be(1);

        await PullAsync(edited());

        (await CarbsAsync()).Should().BeEmpty();
        (await _context.Notes.AsNoTracking().CountAsync()).Should().Be(0);
        (await SelectedAsync(edited())).Should().Be(0);
    }

    [Fact]
    public async Task Carbs_a_failed_drop_left_beside_unread_insulin_are_dropped_by_the_next_sync()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30, notes: "Synthetic note"));
        var edited = () => Document("Meal Bolus", unread: UnreadDoses.Insulin, notes: "Synthetic note");
        await PullAsync(edited());
        await _context.CarbIntakes.IgnoreQueryFilters()
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.DeletedAt, (DateTime?)null));
        (await CarbsAsync()).Should().ContainSingle();

        (await SelectedAsync(edited())).Should().Be(1);
        await PullAsync(edited());

        (await CarbsAsync()).Should().BeEmpty();
        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2);
        (await SelectedAsync(edited())).Should().Be(0);
    }

    [Fact]
    public async Task An_unread_version_that_returns_after_another_is_written_again()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30, notes: "Synthetic note A"));
        var first = () => Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, notes: "Synthetic note A");
        await PullAsync(first());
        await PullAsync(Document("Meal Bolus", insulin: 2.5, unread: UnreadDoses.Carbs, notes: "Synthetic note B"));

        (await SelectedAsync(first())).Should().Be(1);
        await PullAsync(first());

        (await _context.Notes.AsNoTracking().SingleAsync()).Text.Should().Be("Synthetic note A");
        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2.5);
        (await CarbsAsync()).Should().ContainSingle().Which.Carbs.Should().Be(45);
        (await SelectedAsync(first())).Should().Be(0);
    }

    /// <summary>A kept row holds its old fingerprint, which alone would have every sync write the document again.</summary>
    [Fact]
    public async Task The_recent_path_writes_an_unread_document_once_and_then_its_corrected_version()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        var before = (await BolusesAsync()).Single();
        var unread = () => Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, at: Later);
        (await SelectedAsync(unread())).Should().Be(1);
        await PullAsync(unread());
        (await SelectedAsync(unread())).Should().Be(0);

        var corrected = () => Document("Meal Bolus", insulin: 2.5, carbs: 45, at: Later);
        (await SelectedAsync(corrected())).Should().Be(1);
        await PullAsync(corrected());

        var bolus = (await BolusesAsync()).Should().ContainSingle().Subject;
        (bolus.Id, bolus.Insulin, bolus.Timestamp).Should().Be((before.Id, 2.5, Time(Later)));
    }

    [Fact]
    public async Task A_delete_upstream_takes_a_dose_kept_at_its_old_time()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        await PullAsync(Document("Meal Bolus", carbs: 30, unread: UnreadDoses.Insulin, at: Later));

        await Decomposer().DeleteFromSourceAsync(Source, new HashSet<string> { Key });

        (await BolusesAsync()).Should().BeEmpty();
        (await CarbsAsync()).Should().BeEmpty();
    }

    private async Task<StoredTreatmentKey?> KeptAsync(
        Treatment document, string source = Source, TreatmentDecomposer? decomposer = null)
    {
        _context.ChangeTracker.Clear();
        return (await (decomposer ?? Decomposer()).GetKeptDosesAsync(source, [document])).GetValueOrDefault(document);
    }

    /// <summary>Only the row of the dose that cannot be read is kept; the document's other rows follow it.</summary>
    [Fact]
    public async Task The_row_kept_for_an_unread_dose_is_named_with_its_own_time()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        var unread = Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, at: Later);
        await PullAsync(unread);

        (await KeptAsync(unread)).Should().Be(new StoredTreatmentKey(Key, Time(At)));
        (await KeptAsync(unread, DataSources.DexcomConnector)).Should().BeNull();
        (await KeptAsync(Document("Meal Bolus", insulin: 2, carbs: 45, at: Later))).Should().BeNull();
    }

    [Fact]
    public async Task A_treatment_that_keeps_two_unread_doses_is_named_with_the_time_of_the_later_one()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        await PullAsync(Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, at: Later));
        var unread = Document("Meal Bolus", unread: UnreadDoses.Insulin | UnreadDoses.Carbs, at: Later + 600_000);
        await PullAsync(unread);

        (await KeptAsync(unread)).Should().Be(new StoredTreatmentKey(Key, Time(Later)));
    }

    /// <summary>The create gives the treatment its row's uuid as id, which no row is stored under.</summary>
    [Fact]
    public async Task The_row_kept_for_a_treatment_the_create_renamed_is_named_by_the_id_it_is_stored_under()
    {
        await PullAsync(Document("Meal Bolus", insulin: 2, carbs: 30));
        var unread = Document("Meal Bolus", carbs: 45, unread: UnreadDoses.Insulin, at: Later);
        var decomposer = Decomposer();
        await decomposer.ResolveStoredIdentitiesAsync([unread]);
        await PullAsync(unread, decomposer);
        unread.Id = Guid.CreateVersion7().ToString();

        (await KeptAsync(unread, decomposer: decomposer)).Should().Be(new StoredTreatmentKey(Key, Time(At)));
    }

    [Fact]
    public async Task A_treatment_whose_unread_dose_was_never_stored_keeps_none()
    {
        var unread = Document("Meal Bolus", carbs: 30, unread: UnreadDoses.Insulin);
        await PullAsync(unread);
        (await CarbsAsync()).Should().ContainSingle();

        (await KeptAsync(unread)).Should().BeNull();
    }

    /// <summary>The edit is recorded as applied under a fingerprint of its own, so removing the dose after it is an edit again.</summary>
    [Fact]
    public async Task An_upstream_edit_of_a_sent_bolus_to_unread_insulin_keeps_it_until_the_insulin_is_removed()
    {
        await PullAsync(Document("Correction Bolus", insulin: 2));
        var sent = WriteBackFingerprint.Accepted(
            null, [WriteBackFingerprint.Of(Document("Correction Bolus", insulin: 2))], DateTimeOffset.UtcNow);
        await _context.Boluses.ExecuteUpdateAsync(b => b
            .SetProperty(x => x.DataSource, "aaps")
            .SetProperty(x => x.WrittenLive, true)
            .SetProperty(x => x.WriteBackSentFingerprint, sent));

        await PullAsync(Document("Correction Bolus", unread: UnreadDoses.Insulin));
        (await BolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(2);

        await PullAsync(Document("Correction Bolus"));
        (await BolusesAsync()).Should().BeEmpty();
    }

    public static TheoryData<string, double?, UnreadDoses> NeverStored => new()
    {
        { "Correction Bolus", null, UnreadDoses.Insulin },
        { "Correction Bolus", 0, UnreadDoses.Insulin },
        { "Meal Bolus", 0, UnreadDoses.Insulin },
        { "Carb Correction", null, UnreadDoses.Insulin },
        { "Carb Correction", null, UnreadDoses.Carbs },
        { "Meal Bolus", null, UnreadDoses.Insulin | UnreadDoses.Carbs },
        { "Temp Basal", null, UnreadDoses.Rate },
    };

    [Theory]
    [MemberData(nameof(NeverStored))]
    public async Task A_document_never_stored_stores_no_zero_for_an_unread_dose(string eventType, double? carbs, UnreadDoses unread)
    {
        await PullAsync(Document(eventType, carbs: carbs, unread: unread));
        var imported = await ImportAsync(Document(eventType, carbs: carbs, unread: unread));

        imported.SkippedUnreadDoses.Should().Be(1);
        (await BolusesAsync()).Should().BeEmpty();
        (await CarbsAsync()).Should().BeEmpty();
        (await TempBasalsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_import_puts_no_zero_over_stored_carbs_or_a_stored_rate()
    {
        await PullAsync(Document("Carb Correction", carbs: 30));
        (await ImportAsync(Document("Carb Correction", unread: UnreadDoses.Carbs))).SkippedUnreadDoses.Should().Be(1);
        (await CarbsAsync()).Should().ContainSingle().Which.Carbs.Should().Be(30);
        await _context.CarbIntakes.ExecuteDeleteAsync();

        await PullAsync(TempBasal(0.8));
        (await ImportAsync(TempBasal(null, UnreadDoses.Rate))).SkippedUnreadDoses.Should().Be(1);
        (await TempBasalsAsync()).Should().ContainSingle().Which.Rate.Should().Be(0.8);
    }
}
