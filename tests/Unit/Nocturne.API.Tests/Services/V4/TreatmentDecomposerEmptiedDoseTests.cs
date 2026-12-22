using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The Nightscout connector reads a pulled bolus's insulin from <c>insulin</c> alone, so a dose it pulls with
/// no insulin and no carbs holds nothing. An upstream edit that leaves a bolus write-back sent so removes it, as
/// the system; the same document pulled first, or as a copy of a record Nocturne did not send, stores nothing
/// and removes nothing. An import reads a dose the same way and removes nothing at all. An upload keeps the dose it was sent.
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

    private readonly ListLogger<TreatmentDecomposer> _log = TreatmentDecomposerDoubles.Logger();

    private TreatmentDecomposer Decomposer(IAuditContext? audit = null) =>
        TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), audit ?? new AuditContext(), logger: _log);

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

    private async Task<Guid> SeedBolusAsync(string dataSource, bool writtenLive, string? sent, string legacyId = Key)
    {
        var id = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity
        {
            Id = id,
            TenantId = TenantId,
            LegacyId = legacyId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Insulin = 2,
            DataSource = dataSource,
            WrittenLive = writtenLive,
            WriteBackSentFingerprint = sent,
            CorrelationId = Guid.CreateVersion7(),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    private async Task<Guid> SeedCarbsAsync(string dataSource, string legacyId, Guid correlation, string? sent)
    {
        var id = Guid.CreateVersion7();
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = id,
            TenantId = TenantId,
            LegacyId = legacyId,
            Carbs = 30,
            DataSource = dataSource,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            CorrelationId = correlation,
            WrittenLive = true,
            WriteBackSentFingerprint = sent,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    /// <summary>Links <paramref name="primary"/> and <paramref name="copy"/> as one duplicate group led by <paramref name="primary"/>.</summary>
    private async Task<Guid> LinkAsync(RecordType type, Guid primary, Guid copy)
    {
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(Link(primary, isPrimary: true), Link(copy, isPrimary: false));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return canonical;

        LinkedRecordEntity Link(Guid recordId, bool isPrimary) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            CanonicalId = canonical,
            RecordType = RecordTypeKeys.Key(type),
            RecordId = recordId,
            SourceTimestamp = At,
            DataSource = "aaps",
            IsPrimary = isPrimary,
            SysCreatedAt = DateTime.UtcNow,
        };
    }

    private Task<Guid> PrimaryOfAsync(Guid canonical) =>
        _context.LinkedRecords.AsNoTracking().Where(l => l.CanonicalId == canonical && l.IsPrimary).Select(l => l.RecordId).SingleAsync();

    private static string SentOnce() => Sent(Dose("Correction Bolus", 2));

    private static string Sent(Treatment treatment) =>
        WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(treatment)], DateTimeOffset.UtcNow);

    private async Task PullAsync(Treatment treatment)
    {
        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([treatment], WriteOrigin.Live);
    }

    private async Task<TreatmentDecomposition> ImportAsync(Treatment treatment)
    {
        using (NightscoutImport.Begin())
            return await Decomposer().DecomposeBatchAsync([treatment], WriteOrigin.Backfill);
    }

    private List<IReadOnlyDictionary<string, object?>> Logged(LogLevel level) =>
        [.. _log.Entries.Zip(_log.Properties).Where(e => e.First.Level == level).Select(e => e.Second)];

    private Task<List<BolusEntity>> AllBolusesAsync() =>
        _context.Boluses.IgnoreQueryFilters().AsNoTracking().Where(b => b.LegacyId == Key).ToListAsync();

    [Fact]
    public async Task An_upstream_edit_that_removes_a_sent_boluss_insulin_deletes_the_bolus()
    {
        await SeedBolusAsync("aaps", writtenLive: true, SentOnce());

        await PullAsync(Dose("Correction Bolus", insulin: null));

        (await AllBolusesAsync()).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    /// <summary>The import leaves the bolus and does not keep the edit as applied, so the pull after it settles it.</summary>
    [Fact]
    public async Task An_imported_edit_that_removes_a_sent_boluss_insulin_leaves_the_bolus_to_the_next_pull()
    {
        await SeedBolusAsync("aaps", writtenLive: true, SentOnce());

        var result = await ImportAsync(Dose("Correction Bolus", insulin: null));

        result.SkippedEmptyDoses.Should().Be(1);
        result.SkippedUnsupported.Should().Be(0);
        (await AllBolusesAsync()).Should().ContainSingle().Which.Should().Match<BolusEntity>(b => b.DeletedAt == null && b.Insulin == 2);

        await PullAsync(Dose("Correction Bolus", insulin: null));

        (await AllBolusesAsync()).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    public async Task An_imported_dose_with_neither_field_stores_nothing_and_is_counted(string eventType)
    {
        var result = await ImportAsync(Dose(eventType, insulin: null));

        result.SkippedEmptyDoses.Should().Be(1);
        (await AllBolusesAsync()).Should().BeEmpty();
        (await _context.CarbIntakes.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_imported_dose_with_neither_field_keeps_its_note()
    {
        var dose = Dose("Correction Bolus", insulin: null);
        dose.Notes = "Changed the pen needle";

        var result = await ImportAsync(dose);

        result.SkippedEmptyDoses.Should().Be(0, "a part of the treatment is stored");
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.Notes.AsNoTracking().SingleAsync()).Text.Should().Be("Changed the pen needle");
    }

    [Fact]
    public async Task An_imported_dose_with_an_explicit_insulin_of_zero_is_stored()
    {
        var result = await ImportAsync(Dose("Correction Bolus", insulin: 0));

        result.SkippedEmptyDoses.Should().Be(0);
        (await AllBolusesAsync()).Should().ContainSingle().Which.Insulin.Should().Be(0);
    }

    /// <summary>
    /// Insulin the import could not take is counted as that alone: not as a dose with none, nor as a kind Nocturne
    /// does not store, and no zero dose stands in for it.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus", null)]
    [InlineData("Correction Bolus", 0d)]
    [InlineData("Meal Bolus", 0d)]
    [InlineData("Unlisted Kind", null)]
    public async Task An_imported_treatment_with_nothing_but_insulin_not_taken_stores_nothing_and_says_so(string eventType, double? carbs)
    {
        var dose = Dose(eventType, insulin: null, carbs);
        dose.InsulinNotTaken = true;

        var result = await ImportAsync(dose);

        (result.SkippedInsulinNotTaken, result.SkippedEmptyDoses, result.SkippedUnsupported).Should().Be((1, 0, 0));
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("Skipped 1 treatments from Nightscout whose insulin could not be read");
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_imported_meal_whose_insulin_was_not_taken_keeps_its_carbs()
    {
        var meal = Dose("Meal Bolus", insulin: null, carbs: 30);
        meal.InsulinNotTaken = true;

        var result = await ImportAsync(meal);

        result.SkippedInsulinNotTaken.Should().Be(0, "a part of the treatment is stored");
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.CarbIntakes.SingleAsync()).Carbs.Should().Be(30);
    }

    /// <summary>Only an import counts the insulin it did not take. A pull says what it always did of the same dose.</summary>
    [Theory]
    [InlineData("Correction Bolus", 1, 0)]
    [InlineData("Unlisted Kind", 0, 1)]
    public async Task A_pulled_dose_whose_insulin_was_not_taken_is_counted_as_any_other(string eventType, int emptyDoses, int unsupported)
    {
        var dose = Dose(eventType, insulin: null);
        dose.InsulinNotTaken = true;

        TreatmentDecomposition result;
        using (NightscoutPull.Begin())
            result = await Decomposer().DecomposeBatchAsync([dose], WriteOrigin.Live);

        (result.SkippedInsulinNotTaken, result.SkippedEmptyDoses, result.SkippedUnsupported).Should().Be((0, emptyDoses, unsupported));
        _log.Messages.Should().NotContain(m => m.Contains("insulin could not be read"));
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

    [Theory]
    [InlineData(10d, null)]
    [InlineData(null, 15d)]
    public async Task A_pulled_meal_with_only_fat_or_protein_keeps_the_intake_without_a_bolus(double? fat, double? protein)
    {
        var meal = Dose("Meal Bolus", insulin: null);
        meal.Fat = fat;
        meal.Protein = protein;

        await PullAsync(meal);

        (await AllBolusesAsync()).Should().BeEmpty();
        var intake = await _context.CarbIntakes.SingleAsync();
        (intake.FatGrams, intake.ProteinGrams).Should().Be((fat, protein));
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

    /// <summary>
    /// An upstream edit of an override write-back sent is decomposed again, as the crawl writes it, and not left to the
    /// rule its span is kept by.
    /// </summary>
    [Fact]
    public async Task The_recent_path_decomposes_an_upstream_edit_of_a_sent_override_again()
    {
        Treatment Override(double duration) => new()
        {
            Id = Key,
            UpstreamIdentifier = Key,
            EventType = "Temporary Override",
            Mills = At,
            Duration = duration,
            Reason = "Custom",
            DataSource = DataSources.NightscoutConnector,
        };
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Source = "aaps",
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(60),
            WrittenLive = true,
            WriteBackSentFingerprint = Sent(Override(60)),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        TreatmentRepublish republish;
        using (NightscoutPull.Begin())
            republish = await Decomposer().SelectForRepublishAsync(DataSources.NightscoutConnector, [Override(30)]);

        republish.Decompose.Should().ContainSingle();
        republish.Spans.Should().BeEmpty();
    }

    /// <summary>
    /// The edit changed Nightscout's copy of the record, not what another source reported, so another source's
    /// copy of the same bolus is kept and leads its duplicate group.
    /// </summary>
    [Fact]
    public async Task An_emptied_edit_keeps_another_sources_copy_of_the_bolus_and_promotes_it()
    {
        var sent = await SeedBolusAsync("aaps", writtenLive: true, SentOnce());
        var pump = await SeedBolusAsync("pump-connector", writtenLive: false, sent: null, legacyId: "pump-1");
        var group = await LinkAsync(RecordType.Bolus, sent, pump);

        await PullAsync(Dose("Correction Bolus", insulin: null));

        var boluses = await _context.Boluses.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(b => b.Id);
        boluses[sent].DeletedAt.Should().NotBeNull();
        boluses[pump].DeletedAt.Should().BeNull();
        (await PrimaryOfAsync(group)).Should().Be(pump);
    }

    [Fact]
    public async Task An_upstream_edit_that_drops_a_meals_carbs_keeps_another_sources_copy_and_promotes_it()
    {
        var meal = Dose("Meal Bolus", 2, carbs: 30);
        await SeedBolusAsync("aaps", writtenLive: true, Sent(meal));
        var correlation = (await _context.Boluses.AsNoTracking().SingleAsync()).CorrelationId!.Value;
        var sentCarbs = await SeedCarbsAsync("aaps", Key, correlation, Sent(meal));
        var otherCarbs = await SeedCarbsAsync("other-app", "other-1", Guid.CreateVersion7(), sent: null);
        var group = await LinkAsync(RecordType.CarbIntake, sentCarbs, otherCarbs);

        await PullAsync(Dose("Meal Bolus", insulin: 2));

        var carbs = await _context.CarbIntakes.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(c => c.Id);
        carbs[sentCarbs].DeletedAt.Should().NotBeNull();
        carbs[otherCarbs].DeletedAt.Should().BeNull();
        (await PrimaryOfAsync(group)).Should().Be(otherCarbs);
        (await _context.Boluses.SingleAsync()).Insulin.Should().Be(2);
        Logged(LogLevel.Information).Should().ContainSingle(p => Equals(p.GetValueOrDefault("RecordType"), "CarbIntake"))
            .Which["Reason"].Should().Be("treatment_reclassified", "a dose the edit kept is not an emptied one");
    }

    /// <summary>
    /// Every drop is system-attributed, even for a person's upload, so it is recorded as one summary row under the
    /// system actor that names the cause of the drop. An upstream edit that leaves a dose is a reclassification.
    /// </summary>
    [Theory]
    [InlineData(true, null, "treatment_emptied_upstream")]
    [InlineData(true, 1d, "treatment_reclassified")]
    [InlineData(false, 1d, "treatment_reclassified")]
    public async Task A_dropped_span_is_recorded_under_the_cause_of_its_drop(bool upstreamEdit, double? insulin, string reason)
    {
        var overrideSent = new Treatment { Id = Key, EventType = "Temporary Override", Mills = At, Duration = 60, Reason = "Custom" };
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Source = "aaps",
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            WrittenLive = true,
            WriteBackSentFingerprint = upstreamEdit ? Sent(overrideSent) : null,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var decomposer = Decomposer(new AuditContext
        {
            SubjectId = Guid.CreateVersion7(),
            SubjectName = "owner",
            AuthType = "SessionCookie",
        });

        if (upstreamEdit)
        {
            using (NightscoutPull.Begin())
                await decomposer.DecomposeBatchAsync([Dose("Correction Bolus", insulin)], WriteOrigin.Live);
        }
        else
            await decomposer.DecomposeBatchAsync([Dose("Correction Bolus", insulin)], WriteOrigin.Live);

        (await _context.StateSpans.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().NotBeNull();
        await ShouldRecordOneSystemDropAsync("StateSpan", reason);
        Logged(LogLevel.Information).Should().ContainSingle(p => Equals(p.GetValueOrDefault("RecordType"), "StateSpan"))
            .Which["Reason"].Should().Be(reason);
    }

    /// <summary>
    /// A device change another source also reported is kept when an upstream edit turns Nocturne's copy into a note,
    /// and is replayed as the record of the change in place of the one deleted.
    /// </summary>
    [Fact]
    public async Task An_upstream_edit_that_drops_a_device_change_replays_another_sources_copy_in_its_place()
    {
        var siteChange = Dose("Site Change", insulin: null);
        var sent = SeedDeviceEvent("aaps", Key, Sent(siteChange));
        var pump = SeedDeviceEvent("pump-connector", "pump-1", sent: null);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var group = await LinkAsync(RecordType.DeviceEvent, sent, pump);
        var reactor = new Mock<IDeviceEventReactor>();
        var note = Dose("Note", insulin: null);
        note.Notes = "Moved to a note";

        using (NightscoutPull.Begin())
        {
            await TreatmentDecomposerDoubles.Stored(
                    _factory, Mock.Of<IDuplicateLinker>(), new AuditContext(), deviceEventReactor: reactor.Object)
                .DecomposeBatchAsync([note], WriteOrigin.Live);
        }

        (await PrimaryOfAsync(group)).Should().Be(pump);
        reactor.Verify(r => r.OnDeletedAsync(
            It.Is<IReadOnlyList<Nocturne.Core.Models.V4.DeviceEvent>>(d => d.Single().Id == sent), It.IsAny<CancellationToken>()));
        reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<Nocturne.Core.Models.V4.DeviceEvent>>(d => d.Single().Id == pump), It.IsAny<CancellationToken>()));
    }

    /// <summary>A dropped profile activation settles again the activation it had ended.</summary>
    [Fact]
    public async Task A_switch_uploaded_again_as_a_note_leaves_the_switch_it_ended_running()
    {
        static Treatment Switch(string id, long mills, string profile) =>
            new() { Id = id, EventType = "Profile Switch", Mills = mills, EnteredBy = "careportal", Profile = profile };
        var decomposer = Decomposer();
        await decomposer.DecomposeBatchAsync([Switch("a", At, "Weekday")], WriteOrigin.Live);
        await decomposer.DecomposeBatchAsync([Switch("b", At + 3_600_000, "Weekend")], WriteOrigin.Live);

        await decomposer.DecomposeBatchAsync(
            [new Treatment { Id = "b", EventType = "Note", Mills = At + 3_600_000, EnteredBy = "careportal", Notes = "Weekend" }],
            WriteOrigin.Live);

        var activations = await _context.ProfileActivations.IgnoreQueryFilters().AsNoTracking()
            .ToDictionaryAsync(a => a.LegacyId!);
        activations["b"].DeletedAt.Should().NotBeNull();
        activations["a"].EndTimestamp.Should().BeNull();
    }

    private Guid SeedDeviceEvent(string dataSource, string legacyId, string? sent)
    {
        var id = Guid.CreateVersion7();
        _context.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = id,
            TenantId = TenantId,
            LegacyId = legacyId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            EventType = nameof(DeviceEventType.SiteChange),
            DataSource = dataSource,
            WrittenLive = true,
            WriteBackSentFingerprint = sent,
            CorrelationId = Guid.CreateVersion7(),
        });
        return id;
    }

    [Fact]
    public async Task An_emptied_edit_logs_its_drop_under_the_emptied_reason()
    {
        await SeedBolusAsync("aaps", writtenLive: true, SentOnce());

        await PullAsync(Dose("Correction Bolus", insulin: null));

        var dropped = Logged(LogLevel.Information).Should().ContainSingle(p => Equals(p.GetValueOrDefault("RecordType"), "Bolus")).Subject;
        dropped["Reason"].Should().Be("treatment_emptied_upstream");
        dropped["Count"].Should().Be(1);
        await ShouldRecordOneSystemDropAsync("Bolus", "treatment_emptied_upstream");
    }

    /// <summary>The one audit row a drop writes: a summary under the system actor, never a row per record.</summary>
    private async Task ShouldRecordOneSystemDropAsync(string entityType, string reason)
    {
        var row = (await _context.MutationAuditLog.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.Action.Should().Be("bulk_delete");
        row.EntityType.Should().Be(entityType);
        row.EntityId.Should().BeNull();
        row.ActorSubjectId.Should().BeNull("the drop is system-attributed");
        row.AuthType.Should().Be(SystemAuditContext.SystemAuthType);
        row.ChangesJson.Should().Contain($"\"scope\":\"{reason}\"").And.Contain("\"count\":1");
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    public async Task A_first_pull_of_an_empty_dose_is_logged_as_one_apart_from_an_event_type_nocturne_does_not_store(string eventType)
    {
        var unsupported = Dose("Mystery Event", insulin: null);
        unsupported.Id = "65a1b2c3d4e5f60718293a4c";
        unsupported.UpstreamIdentifier = unsupported.Id;

        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([Dose(eventType, insulin: null), unsupported], WriteOrigin.Live);

        Logged(LogLevel.Information).Should().ContainSingle(p => p.ContainsKey("Count")).Which["Count"].Should().Be(1);
        var warning = _log.WarningEvents.Should().ContainSingle().Subject.Properties;
        warning["EventTypes"].Should().Be("Mystery Event");
        warning["Count"].Should().Be(1);
    }
}
