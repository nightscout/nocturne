using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The legacy ids a decomposed treatment's records are stored under, read and moved with another
/// tenant's and another source's rows under the same ids beside them.
/// </summary>
[Trait("Category", "Unit")]
public class DecomposedTreatmentKeysTests : IDisposable
{
    private const string Connector = "connector";
    private const string Uploader = "uploader";
    private static readonly DateTime Stamp = new(2026, 10, 30, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public DecomposedTreatmentKeysTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant).SeedTenant(_otherTenant, "other");
    }

    public void Dispose() => _db.Dispose();

    private DecomposedTreatmentKeys Keys(Guid tenant) => new(new TestNocturneDbContextFactory(_db.CreateContext(tenant)), TimeProvider.System);

    private static BolusEntity Bolus(string legacyId, string source, string? fingerprint = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Stamp,
        Insulin = 1,
        DataSource = source,
        LegacyId = legacyId,
        UpstreamFingerprint = fingerprint,
    };

    private static NoteEntity Note(string legacyId, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Stamp,
        Text = "note",
        DataSource = source,
        LegacyId = legacyId,
    };

    private static CarbIntakeEntity Carbs(string legacyId, string source, string? fingerprint = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Stamp,
        Carbs = 10,
        DataSource = source,
        LegacyId = legacyId,
        UpstreamFingerprint = fingerprint,
    };

    private static StateSpanEntity Override(string legacyId, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        Category = nameof(StateSpanCategory.Override),
        State = "Custom",
        StartTimestamp = Stamp,
        Source = source,
        LegacyId = legacyId,
    };

    private async Task StoreAsync(Guid tenant, params ITenantScoped[] rows)
    {
        await using var db = _db.CreateContext(tenant);
        foreach (var row in rows)
        {
            row.TenantId = tenant;
            db.Add(row);
        }

        await db.SaveChangesAsync();
    }

    private async Task DeleteAsync(Guid tenant, ITenantScoped row, bool byUser)
    {
        await using var db = _db.CreateContext(tenant);
        row.TenantId = tenant;
        ((ISoftDeletable)row).DeletedAt = Stamp;
        db.Add(row);
        db.Entry(row).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = byUser;
        await db.SaveChangesAsync();
    }

    private async Task<List<(string? LegacyId, string? Source, bool Deleted, bool ByUser)>> BolusesAsync(Guid tenant)
    {
        await using var db = _db.CreateContext(tenant);
        return [.. (await db.Boluses.IncludingDeleted().ToListAsync())
            .Select(b => (b.LegacyId, b.DataSource, b.DeletedAt != null,
                db.Entry(b).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue))];
    }

    [Fact]
    public async Task AnIdIsHeldByALiveRowOfAnySourceOrAUserTombstoneAndNotBySweptRowsOrAnotherTenant()
    {
        await StoreAsync(_tenant, Bolus("live", Uploader), Override("span", Connector));
        await DeleteAsync(_tenant, Note("user-deleted", Connector), byUser: true);
        await DeleteAsync(_tenant, Bolus("swept", Connector), byUser: false);
        await DeleteAsync(_tenant, Override("span-deleted", Connector), byUser: true);
        await StoreAsync(_otherTenant, Bolus("theirs", Connector));

        var held = await Keys(_tenant).GetHeldLegacyIdsAsync(
            ["live", "span", "user-deleted", "swept", "span-deleted", "theirs", "absent"]);

        held.Held.Should().BeEquivalentTo(["live", "span", "user-deleted", "span-deleted"]);
        held.DeletedByUser.Should().BeEquivalentTo(["user-deleted", "span-deleted"]);
    }

    [Fact]
    public async Task ALiveRowBesideAUserTombstoneHoldsTheIdAsStored()
    {
        await StoreAsync(_tenant, Bolus("both", Connector));
        await DeleteAsync(_tenant, Note("both", Connector), byUser: true);

        var held = await Keys(_tenant).GetHeldLegacyIdsAsync(["both"]);

        held.Held.Should().Equal("both");
        held.DeletedByUser.Should().BeEmpty("the live row governs a re-upload of its id");
    }

    [Fact]
    public async Task TheRowsHoldingAnIdAreReadWithTheClientIdsTheyKeep()
    {
        var live = Bolus("live", Uploader);
        live.AdditionalPropertiesJson = """{"enteredBy":"Trio","id":"a"}""";
        var span = Override("span", Connector);
        span.MetadataJson = """{"NSCLIENT_ID":"n"}""";
        var activation = new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Stamp,
            DataSource = Uploader,
            LegacyId = "activation",
            Phase = "Requested",
            Origin = "Uploader",
            BaseProfileName = "Day",
        };
        var unasked = Bolus("unasked", Uploader);
        unasked.AdditionalPropertiesJson = """{"id":"x"}""";
        var unaskedSpan = Override("unasked-span", Connector);
        unaskedSpan.MetadataJson = """{"id":"y"}""";
        await StoreAsync(_tenant, live, span, activation, unasked, unaskedSpan);
        var userDeleted = Note("user-deleted", Connector);
        userDeleted.AdditionalPropertiesJson = """{"uuid":"u"}""";
        await DeleteAsync(_tenant, userDeleted, byUser: true);
        var deletedSpan = Override("deleted-span", Connector);
        deletedSpan.MetadataJson = """{"id":"d"}""";
        await DeleteAsync(_tenant, deletedSpan, byUser: true);
        var swept = Bolus("swept", Connector);
        swept.AdditionalPropertiesJson = """{"id":"s"}""";
        await DeleteAsync(_tenant, swept, byUser: false);
        var theirs = Bolus("theirs", Connector);
        theirs.AdditionalPropertiesJson = """{"id":"t"}""";
        await StoreAsync(_otherTenant, theirs);
        await using (var db = _db.CreateContext(_tenant))
            await StoreAsync(_tenant, Block(db.Model.FindEntityType(typeof(BolusEntity))!.GetTableName()!, "erased"),
                Block(db.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, "erased-span"));

        var held = await Keys(_tenant).GetHeldClientIdsAsync(
            ["live", "span", "activation", "user-deleted", "deleted-span", "swept", "theirs", "erased", "erased-span", "absent"]);

        held.Select(h => (h.LegacyId, h.Live, string.Join(",", h.ClientIds.Select(id => id ?? "-")))).Should().BeEquivalentTo(
        [
            ("live", true, "a,-,-"), ("span", true, "-,n,-"), ("activation", true, "-,-,-"), ("user-deleted", false, "-,-,u"),
            ("deleted-span", false, "d,-,-"), ("erased", false, "-,-,-"), ("erased-span", false, "-,-,-"),
        ]);
    }

    [Fact]
    public async Task TheLiveRecordsAndSpansOfTheTenantAtEachTimeAreReadWithHiddenCopies()
    {
        static DateTime At(int minutes) => Stamp.AddMinutes(minutes);
        var bolus = Bolus("bolus", Uploader);
        var copy = Bolus("copy", Uploader);
        copy.IsDuplicate = true;
        var tempBasal = new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = At(1),
            Rate = 1,
            DataSource = Uploader,
            LegacyId = "temp-basal",
            Origin = "Manual",
        };
        var span = Override("span", Uploader);
        span.StartTimestamp = At(2);
        var unasked = Bolus("unasked", Uploader);
        unasked.Timestamp = At(3);
        await StoreAsync(_tenant, bolus, copy, tempBasal, span, unasked);
        var deleted = Bolus("deleted", Uploader);
        deleted.Timestamp = At(4);
        await DeleteAsync(_tenant, deleted, byUser: false);
        var theirs = Bolus("theirs", Uploader);
        theirs.Timestamp = At(5);
        await StoreAsync(_otherTenant, theirs);

        var stored = await Keys(_tenant).GetStoredAtAsync([At(0), At(1), At(2), At(4), At(5), At(6)]);

        stored.Records.Select(r => r.LegacyId).Should().BeEquivalentTo("bolus", "copy", "temp-basal");
        stored.Spans.Select(s => s.OriginalId).Should().Equal("span");
    }

    private static RecreationBlockEntity Block(string table, string legacyId) => new()
    {
        RecordTable = table,
        KeyKind = RecreationBlockKind.LegacyId,
        Key = legacyId,
        DeletedAt = Stamp,
    };

    [Fact]
    public async Task AnErasedRecordCountsAsDeleted()
    {
        await using (var db = _db.CreateContext(_tenant))
            await StoreAsync(_tenant, Block(db.Model.FindEntityType(typeof(BolusEntity))!.GetTableName()!, "erased"),
                Block(db.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!, "erased-span"));

        (await Keys(_tenant).GetDeletedLegacyIdsAsync(["erased", "erased-span", "absent"]))
            .Should().BeEquivalentTo(["erased", "erased-span"]);
    }

    [Fact]
    public async Task ADeletedSpanOfARetiredCategoryDoesNotCountAsADeletedRecord()
    {
        var retired = Override("retired-span", Connector);
        retired.Category = "RetiredCategory";
        await DeleteAsync(_tenant, retired, byUser: true);
        await DeleteAsync(_tenant, Override("deleted-span", Connector), byUser: true);

        (await Keys(_tenant).GetDeletedLegacyIdsAsync(["retired-span", "deleted-span"])).Should().Equal("deleted-span");
    }

    [Fact]
    public async Task ARekeyMovesOnlyTheSourcesLiveRowsInTheTenant()
    {
        await StoreAsync(_tenant, Bolus("client", Connector), Carbs("client", Uploader), Override("client", Connector));
        await StoreAsync(_otherTenant, Bolus("client", Connector));

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent("client", "server", Stamp.ToMills())]);

        rekey.Should().Be(new ClientIdRekey(2, Written: true));
        (await BolusesAsync(_tenant)).Should().Equal(("server", Connector, false, false));
        (await BolusesAsync(_otherTenant)).Should().Equal(("client", Connector, false, false));
        await using var db = _db.CreateContext(_tenant);
        (await db.StateSpans.Select(s => s.LegacyId).ToListAsync()).Should().Equal("server");
        (await db.CarbIntakes.Select(c => c.LegacyId).ToListAsync()).Should().Equal("client");
    }

    [Fact]
    public async Task ARekeyCopiesAUserTombstoneOntoEveryEquivalentAndLeavesItInPlace()
    {
        await DeleteAsync(_tenant, Bolus("client", Connector), byUser: true);
        await DeleteAsync(_otherTenant, Bolus("client", Connector), byUser: true);

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector,
        [
            new ClientIdEquivalent("client", "first", Stamp.ToMills()),
            new ClientIdEquivalent("client", "second", Stamp.AddMinutes(5).ToMills()),
        ]);

        rekey.Should().Be(new ClientIdRekey(0, Written: true));
        (await BolusesAsync(_tenant)).Should().BeEquivalentTo(
        [
            ("client", Connector, true, true), ("first", Connector, true, true), ("second", Connector, true, true),
        ]);
        (await BolusesAsync(_otherTenant)).Should().Equal(("client", Connector, true, true));
    }

    [Fact]
    public async Task ATreatmentOfWhichOnePartIsStillLiveMovesWhole()
    {
        await StoreAsync(_tenant, Bolus("client", Connector));
        await DeleteAsync(_tenant, Carbs("client", Connector), byUser: true);

        await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent("client", "server", Stamp.ToMills())]);

        (await BolusesAsync(_tenant)).Should().Equal(
            [("server", Connector, false, false)], "a dose left under the client id is stored again under the server's and counts twice");
        await using var db = _db.CreateContext(_tenant);
        (await db.CarbIntakes.IncludingDeleted().Select(c => new { c.LegacyId, Deleted = c.DeletedAt != null }).ToListAsync())
            .Should().Equal(new { LegacyId = (string?)"server", Deleted = true });
    }

    [Fact]
    public async Task ARekeyNeitherMovesNorCopiesAnotherSourcesTombstoneUnderTheClientId()
    {
        await DeleteAsync(_tenant, Bolus("client", Connector), byUser: true);
        await DeleteAsync(_tenant, Bolus("client", Uploader), byUser: true);

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent("client", "server", Stamp.ToMills())]);

        rekey.Should().Be(new ClientIdRekey(0, Written: true));
        (await BolusesAsync(_tenant)).Should().BeEquivalentTo(
        [
            ("client", Connector, true, true), ("client", Uploader, true, true), ("server", Connector, true, true),
        ]);
    }

    [Fact]
    public async Task ARetiredSpanIsNeitherCopiedNorHoldsTheIdItIsUnder()
    {
        var retired = Override("client", Connector);
        retired.Category = "RetiredCategory";
        await DeleteAsync(_tenant, retired, byUser: true);
        var retiredAtServer = Override("server", Uploader);
        retiredAtServer.Category = "RetiredCategory";
        await DeleteAsync(_tenant, retiredAtServer, byUser: true);
        await StoreAsync(_tenant, Bolus("client", Connector));

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent("client", "server", Stamp.ToMills())]);

        rekey.Should().Be(new ClientIdRekey(1, Written: true));
        (await BolusesAsync(_tenant)).Should().Equal(("server", Connector, false, false));
        await using var db = _db.CreateContext(_tenant);
        (await db.StateSpans.IncludingDeleted().Select(s => s.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["client", "server"], "the retired span stays where it was and is not copied");
    }

    [Fact]
    public async Task ARekeyLeavesAnIdSomethingAlreadyHolds()
    {
        await StoreAsync(_tenant, Bolus("client", Connector), Note("server", Uploader));

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent("client", "server", Stamp.ToMills())]);

        rekey.Should().Be(new ClientIdRekey(0, Written: false));
        (await BolusesAsync(_tenant)).Should().Equal(("client", Connector, false, false));
    }

    [Fact]
    public async Task AHandoverGivesTheRowItsNewIdAndClearsItsSends()
    {
        var row = Carbs("old", Uploader);
        (row.WrittenLive, row.WriteBackSentFingerprint) = (true, "sent");
        var other = Carbs("other", Uploader);
        (other.WrittenLive, other.WriteBackSentFingerprint) = (true, "sent-other");
        await StoreAsync(_tenant, row, other, Note("old", Uploader));

        var moved = await Keys(_tenant).HandOverAsync([Handover(row, "old", "new")]);

        moved.Should().Equal(row.Id);
        await using var db = _db.CreateContext(_tenant);
        (await db.CarbIntakes.Select(c => new { c.Id, c.LegacyId, c.WrittenLive, c.WriteBackSentFingerprint, c.Carbs }).ToListAsync())
            .Should().BeEquivalentTo([
                new { row.Id, LegacyId = (string?)"new", WrittenLive = false, WriteBackSentFingerprint = (string?)null, Carbs = 10.0 },
                new { other.Id, LegacyId = (string?)"other", WrittenLive = true, WriteBackSentFingerprint = (string?)"sent-other", Carbs = 10.0 },
            ]);
    }

    [Fact]
    public async Task AHandoverLeavesARowWhoseNewIdIsHeldOrThatNoLongerHoldsTheOldOne()
    {
        var (toLive, toDeleted, moved) = (Carbs("a", Uploader), Carbs("b", Uploader), Carbs("c", Uploader));
        var theirs = Carbs("d", Uploader);
        await StoreAsync(_tenant, toLive, toDeleted, moved, Carbs("live", Connector),
            Note("a", Uploader), Note("b", Uploader), Note("before", Uploader));
        await DeleteAsync(_tenant, Carbs("user-deleted", Connector), byUser: true);
        await StoreAsync(_otherTenant, theirs, Note("d", Uploader));

        var answer = await Keys(_tenant).HandOverAsync([
            Handover(toLive, "a", "live"), Handover(toDeleted, "b", "user-deleted"),
            Handover(moved, "before", "new-c"), Handover(theirs, "d", "new-d"),
        ]);

        answer.Should().BeEmpty();
        await using var db = _db.CreateContext(_tenant);
        (await db.CarbIntakes.Select(c => c.LegacyId).ToListAsync()).Should().BeEquivalentTo(["a", "b", "c", "live"]);
        await using var otherDb = _db.CreateContext(_otherTenant);
        (await otherDb.CarbIntakes.Select(c => c.LegacyId).ToListAsync()).Should().Equal("d");
    }

    /// <summary>The bolus and the carbs of one meal are both handed over, so neither holds the id for the other.</summary>
    [Fact]
    public async Task AHandoverLeavesRowsWhoseOldIdNothingElseHolds()
    {
        var carbs = Carbs("meal", Uploader);
        (carbs.WrittenLive, carbs.WriteBackSentFingerprint) = (true, "sent");
        var bolus = Bolus("meal", Uploader);
        await StoreAsync(_tenant, carbs, bolus);
        await DeleteAsync(_tenant, Note("meal", Uploader), byUser: true);
        await StoreAsync(_otherTenant, Note("meal", Uploader));
        LegacyIdHandover[] handovers =
            [Handover(carbs, "meal", "new"), new(typeof(Nocturne.Core.Models.V4.Bolus), bolus.Id, "meal", "new")];

        (await Keys(_tenant).HandOverAsync(handovers)).Should().BeEmpty();

        await using (var db = _db.CreateContext(_tenant))
        {
            var kept = await db.CarbIntakes.SingleAsync();
            (kept.LegacyId, kept.WrittenLive, kept.WriteBackSentFingerprint).Should().Be(("meal", true, "sent"));
        }

        await StoreAsync(_tenant, Override("meal", Uploader));

        (await Keys(_tenant).HandOverAsync(handovers)).Should().BeEquivalentTo([carbs.Id, bolus.Id], "the span holds the id");
    }

    private static LegacyIdHandover Handover(CarbIntakeEntity row, string from, string to) =>
        new(typeof(Nocturne.Core.Models.V4.CarbIntake), row.Id, from, to);

    [Fact]
    public async Task FingerprintsAreReadAndStampedForTheSourceInTheTenantOnly()
    {
        await StoreAsync(_tenant, Bolus("id", Connector, "old"), Note("id", Connector), Carbs("id", Uploader, "theirs"));
        await StoreAsync(_otherTenant, Bolus("id", Connector));
        var keys = Keys(_tenant);

        (await keys.GetFingerprintsFromSourceAsync(Connector, ["id"]))["id"].Select(f => f.Fingerprint)
            .Should().BeEquivalentTo(["old", null]);

        await keys.StampUnfingerprintedAsync(Connector, new Dictionary<string, string> { ["id"] = "new" });

        await using var db = _db.CreateContext(_tenant);
        (await db.Notes.Select(n => n.UpstreamFingerprint).ToListAsync()).Should().Equal("new");
        (await db.Boluses.Select(b => b.UpstreamFingerprint).ToListAsync()).Should().Equal("old");
        (await db.CarbIntakes.Select(c => c.UpstreamFingerprint).ToListAsync()).Should().Equal("theirs");
        await using var other = _db.CreateContext(_otherTenant);
        (await other.Boluses.Select(b => b.UpstreamFingerprint).ToListAsync()).Should().Equal([(string?)null]);
    }

    [Fact]
    public async Task OnlyTheTempBasalsMarkedInTheTenantAreReadAsKeptForAnUnreadDose()
    {
        static TempBasalEntity TempBasal(string legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Stamp,
            Rate = 0.8,
            Origin = "Algorithm",
            DataSource = Connector,
            LegacyId = legacyId,
            UpstreamFingerprint = "old",
        };
        await StoreAsync(_tenant, TempBasal("marked"), TempBasal("other"), Bolus("marked", Connector, "old"));
        await StoreAsync(_otherTenant, TempBasal("marked"));

        await Keys(_tenant).MarkTempBasalsKeptForUnreadAsync(["marked"]);

        (await Keys(_tenant).GetTempBasalsKeptForUnreadAsync(["marked", "other"])).Should().Equal("marked");
        (await Keys(_otherTenant).GetTempBasalsKeptForUnreadAsync(["marked"])).Should().BeEmpty();
        await using var db = _db.CreateContext(_tenant);
        (await db.Boluses.Select(b => b.UpstreamFingerprint).SingleAsync()).Should().Be("old");
    }

    [Fact]
    public async Task FingerprintsAreNeitherReadNorStampedOnAnActivitysExerciseSpanUnderTheSameId()
    {
        var treatmentExercise = Exercise("treatment-exercise", "treatment-fp");
        treatmentExercise.MetadataJson = StateSpanMetadataExtensions.TreatmentsCollectionJson;
        await StoreAsync(_tenant, Bolus("shared", Connector, "bolus-fp"), Exercise("shared", null), treatmentExercise);
        var keys = Keys(_tenant);

        var read = await keys.GetFingerprintsFromSourceAsync(Connector, ["shared", "treatment-exercise"]);
        await keys.StampUnfingerprintedAsync(Connector, new Dictionary<string, string> { ["shared"] = "new" });

        read["shared"].Should().Equal(new StoredFingerprint("bolus-fp", typeof(Nocturne.Core.Models.V4.Bolus)));
        read["treatment-exercise"].Should().Equal(new StoredFingerprint("treatment-fp", typeof(StateSpan)));
        await using var db = _db.CreateContext(_tenant);
        (await db.StateSpans.Where(s => s.LegacyId == "shared").Select(s => s.UpstreamFingerprint).SingleAsync())
            .Should().BeNull("an exercise span an activity wrote is the activity's to fingerprint");
    }

    private const string Uuid = "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b";
    private const string OtherUuid = "1c9f0a8b-2d3e-4f5a-9b0c-1d2e3f4a5b6c";

    private async Task StoreUpperAsync(Guid tenant, params ITenantScoped[] rows)
    {
        await StoreAsync(tenant, rows);
        await using var db = _db.CreateContext(tenant);
        foreach (var table in new[] { typeof(BolusEntity), typeof(NoteEntity), typeof(StateSpanEntity) })
        {
            var entity = db.Model.FindEntityType(table)!;
            var column = entity.FindProperty("LegacyId")!.GetColumnName();
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {entity.GetTableName()} SET {column} = upper({column}) WHERE {column} = {{0}}", Uuid);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowStoredUnderTheUpperCaseOfAUuidIsRekeyedAndStampedByEitherCase(bool sentUpper)
    {
        await StoreUpperAsync(_tenant, Bolus(Uuid, Connector), Note(Uuid, Connector), Override(Uuid, Connector),
            Bolus(OtherUuid, Connector));
        var sent = sentUpper ? Uuid.ToUpperInvariant() : Uuid;
        var keys = Keys(_tenant);

        (await keys.GetFingerprintsFromSourceAsync(Connector, [sent])).Values.Single()
            .Should().HaveCount(3, "the bolus, the note and the span all hold the id");
        await keys.StampUnfingerprintedAsync(Connector, new Dictionary<string, string> { [sent] = "fp" });

        await using (var db = _db.CreateContext(_tenant))
        {
            (await db.Boluses.Select(b => new { b.LegacyId, b.UpstreamFingerprint }).ToListAsync())
                .Should().BeEquivalentTo([new { LegacyId = (string?)Uuid, UpstreamFingerprint = (string?)"fp" },
                    new { LegacyId = (string?)OtherUuid, UpstreamFingerprint = (string?)null }]);
            (await db.Notes.Select(n => n.UpstreamFingerprint).SingleAsync()).Should().Be("fp");
            (await db.StateSpans.Select(s => s.UpstreamFingerprint).SingleAsync()).Should().Be("fp");
        }

        var rekey = await Keys(_tenant).RekeyClientIdsAsync(Connector, [new ClientIdEquivalent(sent, "server", Stamp.ToMills())]);

        rekey.Should().Be(new ClientIdRekey(3, Written: true));
        (await BolusesAsync(_tenant)).Select(b => b.LegacyId).Should().BeEquivalentTo(["server", OtherUuid]);
    }

    [Fact]
    public async Task AClampedWritersGroupRows_CarryEachRowsSourceAndTheSyncIdOfATableThatKeepsOne()
    {
        var bolus = Bolus("t-1", Connector);
        bolus.SyncIdentifier = "s-1";
        await StoreAsync(_tenant, bolus, Bolus("t-2", Connector), new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Stamp,
            DataSource = Uploader,
            LegacyId = "t-1",
        });
        var clamped = new CategoryReadContext();
        clamped.ClampMemberHistory();
        var keys = new DecomposedTreatmentKeys(
            new TestNocturneDbContextFactory(_db.CreateContext(_tenant).ReadingFrom(reader: clamped)), TimeProvider.System);

        var rows = await keys.GetStoredGroupRowsAsync(["t-1"]);

        rows.Should().BeEquivalentTo([
            new StoredGroupRow(typeof(Nocturne.Core.Models.V4.Bolus), "t-1", null, Connector, "s-1"),
            new StoredGroupRow(typeof(Nocturne.Core.Models.V4.BolusCalculation), "t-1", null, Uploader, null),
        ]);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("""{"eventType":"Bolus Wizard"}""", false, true)]
    [InlineData(null, true, true)]
    public async Task AClampedWritersGroupRows_TellAnUploadedCalculationFromAPumps(string? properties, bool linked, bool uploaded)
    {
        var calculation = new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Stamp,
            DataSource = Connector,
            LegacyId = "t-1",
            AdditionalPropertiesJson = properties,
        };
        var bolus = Bolus("t-1", Connector);
        bolus.BolusCalculationId = linked ? calculation.Id : null;
        await StoreAsync(_tenant, bolus, calculation);
        var clamped = new CategoryReadContext();
        clamped.ClampMemberHistory();
        var keys = new DecomposedTreatmentKeys(
            new TestNocturneDbContextFactory(_db.CreateContext(_tenant).ReadingFrom(reader: clamped)), TimeProvider.System);

        var rows = await keys.GetStoredGroupRowsAsync(["t-1"]);

        rows.Should().ContainSingle(r => r.Model == typeof(Nocturne.Core.Models.V4.BolusCalculation))
            .Which.IsUploadedCalculation.Should().Be(uploaded);
    }

    private static StateSpanEntity Exercise(string legacyId, string? fingerprint) => new()
    {
        Id = Guid.CreateVersion7(),
        Category = nameof(StateSpanCategory.Exercise),
        State = "exercise",
        StartTimestamp = Stamp,
        Source = Connector,
        LegacyId = legacyId,
        UpstreamFingerprint = fingerprint,
    };
}
