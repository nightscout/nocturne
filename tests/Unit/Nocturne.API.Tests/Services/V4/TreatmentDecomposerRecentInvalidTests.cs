using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A recent pull that reads <c>isValid: false</c> for a treatment its source stored deletes the stored records,
/// whatever the type and although the fingerprint of the document is the same, and leaves it alone after that.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerRecentInvalidTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000e8");
    private const string Source = DataSources.NightscoutConnector;
    private const string Other = "pump-connector";
    private const long At = 1_780_000_000_000;
    private const string Key = "65a1b2c3d4e5f60718293a4d";
    private const string CarbsKey = "65a1b2c3d4e5f60718293a4e";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly SkippedTreatmentMemo _memo = new();

    public TreatmentDecomposerRecentInvalidTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
    }

    public void Dispose()
    {
        _memo.Dispose();
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private TreatmentDecomposer Decomposer()
    {
        var dedup = Mock.Of<IDuplicateLinker>();
        var audit = new AuditContext();
        var spans = new StateSpanRepository(_factory, dedup, audit, NullLogger<StateSpanRepository>.Instance);
        return TreatmentDecomposerDoubles.Stored(
            _factory, dedup, audit, stateSpans: new StateSpanService(spans, NullLogger<StateSpanService>.Instance), skipped: _memo);
    }

    private static Treatment Document(string eventType, bool? isValid = null)
    {
        var document = new Treatment
        {
            Id = Key,
            UpstreamIdentifier = Key,
            EventType = eventType,
            Mills = At,
            IsValid = isValid,
            DataSource = Source,
        };
        switch (eventType)
        {
            case "Correction Bolus":
                document.Insulin = 2;
                break;
            case "Meal Bolus":
                document.Insulin = 2;
                document.Carbs = 30;
                break;
            case "Carb Correction":
                document.Carbs = 30;
                break;
            case "Temp Basal":
                document.Absolute = 0.8;
                document.Duration = 30;
                break;
            case "Temporary Target":
                document.TargetTop = 140;
                document.TargetBottom = 140;
                document.Units = "mg/dl";
                document.Duration = 45;
                break;
            case "Temporary Override" or "Exercise" or "Profile Switch":
                document.Duration = 45;
                break;
        }

        return document;
    }

    /// <summary>Writes documents as the pull's publish does, their rows stamped with their fingerprints.</summary>
    private async Task PullAsync(params Treatment[] documents)
    {
        _context.ChangeTracker.Clear();
        using (NightscoutPull.Begin())
        using (UpstreamFingerprintScope.Open(documents.ToDictionary(
            d => ((string?)Source, d.Id!), d => (string?)TreatmentDecomposer.UpstreamFingerprint(d))))
            await Decomposer().DecomposeBatchAsync(documents, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
    }

    private async Task<TreatmentRepublish> SelectAsync(Treatment document)
    {
        _context.ChangeTracker.Clear();
        using (NightscoutPull.Begin())
            return await Decomposer().SelectForRepublishAsync(Source, [document]);
    }

    private async Task<int> LiveRowsAsync() =>
        await _context.Boluses.CountAsync() + await _context.CarbIntakes.CountAsync()
        + await _context.TempBasals.CountAsync() + await _context.StateSpans.CountAsync();

    private async Task<Guid> SeedBolusAsync(string source, string legacyId = Key, Guid? correlation = null, string? sent = null)
    {
        var id = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity
        {
            Id = id,
            TenantId = TenantId,
            LegacyId = legacyId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Insulin = 2,
            DataSource = source,
            CorrelationId = correlation ?? Guid.CreateVersion7(),
            WrittenLive = sent is not null,
            WriteBackSentFingerprint = sent,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    [InlineData("Temporary Target")]
    [InlineData("Temporary Override")]
    [InlineData("Exercise")]
    public async Task A_stored_treatment_that_turns_invalid_is_deleted_once_and_comes_back_when_valid(string eventType)
    {
        await PullAsync(Document(eventType));
        var stored = await LiveRowsAsync();
        stored.Should().BePositive();
        (await SelectAsync(Document(eventType))).Count.Should().Be(0, "the source has not changed it");

        var selected = await SelectAsync(Document(eventType, isValid: false));
        selected.Decompose.Should().ContainSingle();
        selected.Spans.Should().BeEmpty("a span is deleted, not written again");
        await PullAsync(Document(eventType, isValid: false));

        (await LiveRowsAsync()).Should().Be(0);
        var again = await SelectAsync(Document(eventType, isValid: false));
        again.Count.Should().Be(0, "it is already deleted");
        again.Unchanged.Should().BeEmpty("it names no record that must stay");
        again.Unwritten.Should().ContainSingle();

        (await SelectAsync(Document(eventType))).Decompose.Should().ContainSingle();
        await PullAsync(Document(eventType));
        (await LiveRowsAsync()).Should().Be(stored);
    }

    [Theory]
    [InlineData("Pump Suspend", "PumpSuspend")]
    [InlineData("Pump Resume", "PumpResume")]
    public async Task A_stored_pump_event_is_selected_only_when_invalid(string eventType, string stored)
    {
        _context.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            EventType = stored,
            DataSource = Source,
        });
        await _context.SaveChangesAsync();

        (await SelectAsync(Document(eventType))).Count.Should().Be(0);
        (await SelectAsync(Document(eventType, isValid: false))).Decompose.Should().ContainSingle();
    }

    [Fact]
    public async Task A_stored_profile_switch_is_selected_when_invalid()
    {
        _context.ProfileActivations.Add(new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Key,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Phase = "Requested",
            Origin = "Uploader",
            BaseProfileName = "Default",
            DataSource = Source,
            UpstreamFingerprint = TreatmentDecomposer.UpstreamFingerprint(Document("Profile Switch")),
        });
        await _context.SaveChangesAsync();

        (await SelectAsync(Document("Profile Switch"))).Count.Should().Be(0);
        (await SelectAsync(Document("Profile Switch", isValid: false))).Decompose.Should().ContainSingle();
    }

    [Fact]
    public async Task An_invalid_treatment_stored_before_fingerprints_is_selected()
    {
        await SeedBolusAsync(Source);

        (await SelectAsync(Document("Correction Bolus", isValid: false))).Decompose.Should().ContainSingle();
    }

    [Fact]
    public async Task An_invalid_treatment_never_stored_is_stored_deleted_and_then_left_alone()
    {
        (await SelectAsync(Document("Correction Bolus", isValid: false))).Decompose.Should().ContainSingle();
        await PullAsync(Document("Correction Bolus", isValid: false));

        (await _context.Boluses.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        (await SelectAsync(Document("Correction Bolus", isValid: false))).Count.Should().Be(0);
    }

    [Fact]
    public async Task What_the_user_deleted_or_another_source_holds_is_not_selected_when_invalid()
    {
        var bolus = await SeedBolusAsync(Other);
        (await SelectAsync(Document("Correction Bolus", isValid: false))).Count.Should().Be(0);

        var row = await _context.Boluses.SingleAsync(b => b.Id == bolus);
        row.DataSource = Source;
        row.DeletedAt = DateTime.UtcNow;
        _context.Entry(row).Property<bool>("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();

        (await SelectAsync(Document("Correction Bolus", isValid: false))).Count.Should().Be(0);
        (await SelectAsync(Document("Correction Bolus"))).Count.Should().Be(0, "a person deleted it, so it does not come back");
    }

    [Fact]
    public async Task A_sent_record_marked_invalid_upstream_is_an_edit_and_its_echo_is_not_selected()
    {
        await SeedBolusAsync(Other, sent: WriteBackFingerprint.Accepted(
            null, [WriteBackFingerprint.Of(Document("Correction Bolus"))], DateTimeOffset.UtcNow));

        (await SelectAsync(Document("Correction Bolus"))).Count.Should().Be(0);
        (await SelectAsync(Document("Correction Bolus", isValid: false))).Decompose.Should().ContainSingle();
    }

    /// <summary>
    /// The document stores nothing as it now is, so only its mark says that the stored record goes. An import removes nothing,
    /// and an upload of a type Nocturne does not store writes nothing.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Temporary Override")]
    public async Task An_invalid_document_of_a_type_that_stores_nothing_deletes_only_as_a_pull(string storedType)
    {
        await PullAsync(Document(storedType));

        using (NightscoutImport.Begin())
            await Decomposer().DecomposeBatchAsync([Document("Mystery Event", isValid: false)], WriteOrigin.Backfill);
        await Decomposer().DecomposeBatchAsync([Document("Mystery Event", isValid: false)], WriteOrigin.Live);
        (await LiveRowsAsync()).Should().Be(1);

        (await SelectAsync(Document("Mystery Event", isValid: false))).Decompose.Should().ContainSingle();
        await PullAsync(Document("Mystery Event", isValid: false));

        (await LiveRowsAsync()).Should().Be(0);
        (await SelectAsync(Document("Mystery Event", isValid: false))).Count.Should().Be(0);
    }

    [Fact]
    public async Task An_invalid_treatment_whose_dose_cannot_be_read_takes_the_stored_dose()
    {
        await PullAsync(Document("Correction Bolus"));
        Treatment Unread()
        {
            var document = Document("Correction Bolus", isValid: false);
            document.Insulin = null;
            document.UnreadDoses = UnreadDoses.Insulin;
            return document;
        }

        (await SelectAsync(Unread())).Decompose.Should().ContainSingle();
        await PullAsync(Unread());

        (await LiveRowsAsync()).Should().Be(0);
        (await SelectAsync(Unread())).Count.Should().Be(0);
    }

    /// <summary>
    /// A stored temp basal refuses a dose under its id (an AAPS that read it with insulin holds it as a bolus), so
    /// the mark on such a dose does not delete it.
    /// </summary>
    [Fact]
    public async Task An_invalid_dose_under_a_stored_temp_basal_is_refused_once_and_then_left_alone()
    {
        await PullAsync(Document("Temp Basal"));

        (await SelectAsync(Document("Correction Bolus", isValid: false))).Decompose.Should().ContainSingle();
        await PullAsync(Document("Correction Bolus", isValid: false));

        (await _context.TempBasals.CountAsync()).Should().Be(1);
        (await SelectAsync(Document("Correction Bolus", isValid: false))).Count.Should().Be(0);
        (await SelectAsync(Document("Temp Basal", isValid: false))).Decompose.Should().ContainSingle();
    }

    /// <summary>The copy of a sent record that Nightscout gave an <c>_id</c> of its own names it by its identifier.</summary>
    [Fact]
    public async Task A_rekeyed_copy_of_a_sent_record_marked_invalid_leaves_one_deleted_row()
    {
        const string sentAs = "0198c0de-0000-7000-8000-0000000000e8";
        Treatment Copy(bool? isValid = null)
        {
            var document = Document("Correction Bolus", isValid);
            document.UpstreamIdentifier = sentAs;
            return document;
        }

        var bolus = await SeedBolusAsync(Other, sentAs, sent: WriteBackFingerprint.Accepted(
            null, [WriteBackFingerprint.Of(Copy())], DateTimeOffset.UtcNow));
        (await SelectAsync(Copy())).Count.Should().Be(0);

        var selected = new List<int>();
        for (var pull = 0; pull < 3; pull++)
        {
            var republish = await SelectAsync(Copy(isValid: false));
            selected.Add(republish.Count);
            if (republish.Count > 0)
                await PullAsync(Copy(isValid: false));
        }

        selected.Should().Equal(1, 0, 0);
        var row = (await _context.Boluses.IgnoreQueryFilters().AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.Id.Should().Be(bolus);
        row.DeletedAt.Should().NotBeNull();
    }

    /// <summary>A bolus and carbs of its group stored apart from it; answers the id of the carbs.</summary>
    private async Task<Guid> SeedMealAsync(
        string? carbsSource = Source, string? carbsKey = CarbsKey, string bolusSource = Source, string? sent = null,
        string? carbsSent = null)
    {
        var correlation = Guid.CreateVersion7();
        await SeedBolusAsync(bolusSource, correlation: correlation, sent: sent);
        var carbs = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = carbsKey,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Carbs = 30,
            DataSource = carbsSource,
            CorrelationId = correlation,
            WriteBackSentFingerprint = carbsSent,
        };
        _context.CarbIntakes.Add(carbs);
        await _context.SaveChangesAsync();
        return carbs.Id;
    }

    private async Task ShouldHoldOnlyAsync(Guid carbs)
    {
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).ToListAsync()).Should().Equal(carbs);
    }

    private static IDisposable AsksNothing() =>
        ServedRecords.Open((_, _) => throw new InvalidOperationException("The source has nothing to say of these carbs."));

    [Fact]
    public async Task An_invalid_meal_takes_its_carbs_stored_under_another_key()
    {
        var carbs = await SeedMealAsync();
        var asked = new List<StoredMealCarbs>();

        using (ServedRecords.Open((question, _) =>
        {
            asked.Add((StoredMealCarbs)question);
            return Task.FromResult(false);
        }))
            await PullAsync(Document("Meal Bolus", isValid: false));

        var about = asked.Should().ContainSingle("only carbs the source no longer serves go with the meal").Subject;
        (about.LegacyId, about.RecordId, about.Meal.Id).Should().Be((CarbsKey, carbs, Key));
        (await LiveRowsAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, CarbsKey)]
    [InlineData(Source, null)]
    [InlineData(Other, CarbsKey)]
    public async Task An_invalid_bolus_leaves_carbs_of_its_group_that_its_source_did_not_send(string? carbsSource, string? carbsKey)
    {
        var carbs = await SeedMealAsync(carbsSource, carbsKey);

        using (AsksNothing())
            await PullAsync(Document("Correction Bolus", isValid: false));

        await ShouldHoldOnlyAsync(carbs);
    }

    /// <summary>A meal of another source that write-back sent as one document.</summary>
    private Task<Guid> SeedSentMealAsync(string? carbsKey = CarbsKey) =>
        SeedMealAsync(Other, carbsKey, Other, WriteBackFingerprint.Accepted(
            null, [WriteBackFingerprint.Of(Document("Meal Bolus"))], DateTimeOffset.UtcNow));

    /// <summary>The source holds the bolus alone, and not because its carbs were removed there, unless they were sent.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_served_without_a_connectors_carbs_takes_them_only_when_they_were_sent(bool carbsSent)
    {
        var sent = WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(Document("Meal Bolus"))], DateTimeOffset.UtcNow);
        await SeedMealAsync(Other, CarbsKey, Other, sent, carbsSent ? sent : null);

        using (ServedRecords.Open((_, _) => Task.FromResult(false)))
            await PullAsync(Document("Correction Bolus"));

        (await _context.CarbIntakes.CountAsync()).Should().Be(carbsSent ? 0 : 1);
    }

    [Fact]
    public async Task A_sent_meal_marked_invalid_takes_its_carbs_of_another_source()
    {
        await SeedSentMealAsync();

        using (ServedRecords.Open((_, _) => Task.FromResult(false)))
            await PullAsync(Document("Meal Bolus", isValid: false));

        (await LiveRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_sent_meal_marked_invalid_leaves_carbs_that_the_source_serves_on_their_own()
    {
        var carbs = await SeedSentMealAsync();

        using (ServedRecords.Open((_, _) => Task.FromResult(true)))
            await PullAsync(Document("Meal Bolus", isValid: false));

        await ShouldHoldOnlyAsync(carbs);
    }

    [Fact]
    public async Task A_sent_meal_marked_invalid_takes_unkeyed_carbs_that_its_document_holds()
    {
        await SeedSentMealAsync(carbsKey: null);

        using (AsksNothing())
            await PullAsync(Document("Meal Bolus", isValid: false));

        (await LiveRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_sent_meal_marked_invalid_leaves_unkeyed_carbs_that_its_document_does_not_hold()
    {
        var carbs = await SeedSentMealAsync(carbsKey: null);

        using (AsksNothing())
            await PullAsync(Document("Correction Bolus", isValid: false));

        await ShouldHoldOnlyAsync(carbs);
    }

    [Fact]
    public async Task An_invalid_bolus_leaves_carbs_whose_own_document_is_in_the_batch()
    {
        var carbs = await SeedMealAsync();
        var own = Document("Carb Correction");
        own.Id = own.UpstreamIdentifier = CarbsKey;

        using (AsksNothing())
            await PullAsync(Document("Correction Bolus", isValid: false), own);

        await ShouldHoldOnlyAsync(carbs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_invalid_bolus_leaves_carbs_whose_echo_or_unchanged_document_the_pull_left_out(bool echo)
    {
        var carbs = await SeedMealAsync();
        var own = Document("Carb Correction");
        own.Id = own.UpstreamIdentifier = CarbsKey;

        using (AsksNothing())
        using (LeftOutTreatments.Open(echo ? [own] : [], echo ? [] : [own], []))
            await PullAsync(Document("Correction Bolus", isValid: false));

        await ShouldHoldOnlyAsync(carbs);
    }

    [Fact]
    public async Task An_invalid_bolus_leaves_carbs_that_the_source_still_serves_outside_the_batch()
    {
        var carbs = await SeedMealAsync();

        using (ServedRecords.Open((_, _) => Task.FromResult(true)))
            await PullAsync(Document("Correction Bolus", isValid: false));

        await ShouldHoldOnlyAsync(carbs);
    }

    [Fact]
    public async Task An_invalid_bolus_whose_source_does_not_answer_for_its_carbs_deletes_nothing()
    {
        await SeedMealAsync();

        using (ServedRecords.Open((_, _) =>
            throw new RecordUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: false)))
        {
            var pull = () => PullAsync(Document("Correction Bolus", isValid: false));
            await pull.Should().ThrowAsync<RecordUnansweredException>();
        }

        _context.ChangeTracker.Clear();
        (await LiveRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Another_sources_copy_of_an_invalid_bolus_stays_and_leads_the_group()
    {
        await PullAsync(Document("Correction Bolus"));
        var pulled = await _context.Boluses.AsNoTracking().Select(b => b.Id).SingleAsync();
        var copy = await SeedBolusAsync(Other, legacyId: "pump-1");
        var canonical = Guid.CreateVersion7();
        foreach (var (record, primary) in new[] { (pulled, true), (copy, false) })
        {
            _context.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                CanonicalId = canonical,
                RecordType = RecordTypeKeys.Key(RecordType.Bolus),
                RecordId = record,
                SourceTimestamp = At,
                DataSource = primary ? Source : Other,
                IsPrimary = primary,
                SysCreatedAt = DateTime.UtcNow,
            });
        }
        await _context.SaveChangesAsync();

        await PullAsync(Document("Correction Bolus", isValid: false));

        (await _context.Boluses.AsNoTracking().Select(b => b.Id).ToListAsync()).Should().Equal(copy);
        (await _context.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(copy);
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Temporary Target")]
    public void The_mark_is_not_part_of_the_stored_fingerprint(string eventType)
    {
        TreatmentDecomposer.UpstreamFingerprint(Document(eventType, isValid: true))
            .Should().Be(TreatmentDecomposer.UpstreamFingerprint(Document(eventType)));
    }
}
