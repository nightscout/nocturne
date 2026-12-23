using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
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

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;

    public TreatmentDecomposerRecentInvalidTests()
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

    private TreatmentDecomposer Decomposer()
    {
        var dedup = Mock.Of<IDuplicateLinker>();
        var audit = new AuditContext();
        var spans = new StateSpanRepository(_factory, dedup, audit, NullLogger<StateSpanRepository>.Instance);
        return TreatmentDecomposerDoubles.Stored(
            _factory, dedup, audit, stateSpans: new StateSpanService(spans, NullLogger<StateSpanService>.Instance));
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

    /// <summary>Writes a document as the pull's publish does, its rows stamped with its fingerprint.</summary>
    private async Task PullAsync(Treatment document)
    {
        _context.ChangeTracker.Clear();
        using (NightscoutPull.Begin())
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>
        {
            [(Source, Key)] = TreatmentDecomposer.UpstreamFingerprint(document),
        }))
            await Decomposer().DecomposeBatchAsync([document], WriteOrigin.Live);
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
        (await SelectAsync(Document(eventType, isValid: false))).Count.Should().Be(0, "it is already deleted");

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
    /// The document stores nothing as it now is, so only its mark says that the bolus goes. An import removes nothing,
    /// and an upload of a type Nocturne does not store writes nothing.
    /// </summary>
    [Fact]
    public async Task An_invalid_document_of_a_type_that_stores_nothing_deletes_only_as_a_pull()
    {
        await PullAsync(Document("Correction Bolus"));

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

    [Fact]
    public async Task An_invalid_meal_takes_its_carbs_stored_under_another_key()
    {
        var correlation = Guid.CreateVersion7();
        await SeedBolusAsync(Source, correlation: correlation);
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "65a1b2c3d4e5f60718293a4e",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Carbs = 30,
            DataSource = Source,
            CorrelationId = correlation,
        });
        await _context.SaveChangesAsync();

        await PullAsync(Document("Meal Bolus", isValid: false));

        (await LiveRowsAsync()).Should().Be(0);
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
