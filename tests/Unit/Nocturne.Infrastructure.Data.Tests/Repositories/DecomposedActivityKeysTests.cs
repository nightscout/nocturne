using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// What a re-upload of an activity would find held. An activity is stored as a state span, heart
/// rate, step count or sleep session under its id, so the question spans all four tables.
/// </summary>
[Trait("Category", "Unit")]
public class DecomposedActivityKeysTests : IDisposable
{
    private static readonly DateTime Stamp = new(2026, 10, 30, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public DecomposedActivityKeysTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "site").SeedTenant(_otherTenant, "other");
    }

    public void Dispose() => _db.Dispose();

    private DecomposedActivityKeys Keys(Guid tenant) => new(new TestNocturneDbContextFactory(_db.CreateContext(tenant)));

    private static StateSpanEntity Span(string id) => new()
    {
        Id = Guid.CreateVersion7(),
        Category = "Exercise",
        State = "exercise",
        StartTimestamp = Stamp,
        Source = "connector",
        LegacyId = id,
    };

    private static HeartRateEntity Heart(string id) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Stamp,
        Bpm = 72,
        OriginalId = id,
    };

    private static StepCountEntity Steps(string id) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Stamp,
        Metric = 800,
        OriginalId = id,
    };

    private static SleepSessionEntity Sleep(string id, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTime = Stamp.AddHours(-8),
        EndTime = Stamp,
        Source = source,
        Type = "Overnight",
        DetectionMethod = "Auto",
        OriginalId = id,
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

    [Fact]
    public async Task AnIdHeldByAnyOfTheFourTablesIsHeld()
    {
        await StoreAsync(_tenant, Span("span"), Heart("heart"), Steps("steps"),
            Sleep("sleep", ActivityStateSpanMapper.StoredSleepSessionSource));

        var held = (await Keys(_tenant).GetHeldLegacyIdsAsync(["span", "heart", "steps", "sleep", "absent"])).Held;

        held.Should().BeEquivalentTo(["span", "heart", "steps", "sleep"]);
    }

    [Fact]
    public async Task ASleepSessionOfAnotherSourceDoesNotHoldTheId()
    {
        await StoreAsync(_tenant, Sleep("other-source", "Apple"));

        ((await Keys(_tenant).GetHeldLegacyIdsAsync(["other-source"])).Held).Should().BeEmpty(
            "a session is keyed by source and original id, so another source's session is a different record");
    }

    [Fact]
    public async Task AUserTombstoneHoldsTheIdAndASystemSweepDoesNot()
    {
        var userDeleted = Heart("user-deleted");
        var swept = Heart("swept");
        userDeleted.DeletedAt = Stamp;
        swept.DeletedAt = Stamp;
        await using (var db = _db.CreateContext(_tenant))
        {
            userDeleted.TenantId = swept.TenantId = _tenant;
            db.AddRange(userDeleted, swept);
            db.Entry(userDeleted).Property("DeletedByUser").CurrentValue = true;
            await db.SaveChangesAsync();
        }

        var held = await Keys(_tenant).GetHeldLegacyIdsAsync(["user-deleted", "swept"]);

        held.Held.Should().BeEquivalentTo(["user-deleted"],
            "a delete by the user must not be re-imported; a sweep leaves the record free to be written again");
        held.DeletedByUser.Should().BeEquivalentTo(["user-deleted"]);
    }

    [Fact]
    public async Task ALiveRowBesideAUserTombstoneIsNotDeletedByUser()
    {
        var tombstone = Span("both");
        tombstone.DeletedAt = Stamp;
        await using (var db = _db.CreateContext(_tenant))
        {
            tombstone.TenantId = _tenant;
            db.Add(tombstone);
            db.Entry(tombstone).Property("DeletedByUser").CurrentValue = true;
            await db.SaveChangesAsync();
        }
        await StoreAsync(_tenant, Heart("both"));

        var held = await Keys(_tenant).GetHeldLegacyIdsAsync(["both"]);

        held.Held.Should().BeEquivalentTo(["both"]);
        held.DeletedByUser.Should().BeEmpty("the live heart rate governs the id");
    }

    [Fact]
    public async Task AnotherTenantsRowsHoldNothing()
    {
        await StoreAsync(_otherTenant, Span("theirs"), Heart("theirs-heart"));

        ((await Keys(_tenant).GetHeldLegacyIdsAsync(["theirs", "theirs-heart"])).Held).Should().BeEmpty();
    }

    [Fact]
    public async Task NoIdsHoldNothing()
    {
        ((await Keys(_tenant).GetHeldLegacyIdsAsync([])).Held).Should().BeEmpty();
    }

    private const string Connector = "connector";

    private static StateSpanEntity FromTreatment(string id)
    {
        var span = Span(id);
        span.MetadataJson = StateSpanMetadataExtensions.TreatmentsCollectionJson;
        return span;
    }

    private static T From<T>(T row, string source, DateTime? at = null, string? fingerprint = null) where T : ITenantScoped
    {
        switch (row)
        {
            case HeartRateEntity heart:
                heart.DataSource = source;
                heart.Timestamp = at ?? heart.Timestamp;
                heart.UpstreamFingerprint = fingerprint;
                break;
            case StepCountEntity steps:
                steps.DataSource = source;
                steps.Timestamp = at ?? steps.Timestamp;
                steps.UpstreamFingerprint = fingerprint;
                break;
            case StateSpanEntity span:
                span.Source = source;
                span.StartTimestamp = at ?? span.StartTimestamp;
                span.UpstreamFingerprint = fingerprint;
                break;
        }

        return row;
    }

    [Fact]
    public async Task StoredIdsAreTheSourcesActivitiesInTheWindowOnly()
    {
        var (from, to) = (Stamp.AddHours(-2), Stamp.AddHours(2));
        await StoreAsync(_tenant,
            From(Span("span"), Connector), From(Span("span-at-from"), Connector, from), From(Span("span-at-to"), Connector, to),
            From(Span("span-late"), Connector, to.AddHours(1)), From(Span("their-span"), "uploader"),
            From(Heart("heart"), Connector, Stamp.AddHours(-1)), From(Heart("heart-at-from"), Connector, from),
            From(Heart("heart-at-to"), Connector, to), From(Heart("heart-early"), Connector, from.AddHours(-1)),
            From(Heart("theirs"), "uploader"),
            From(Steps("steps"), Connector, Stamp.AddHours(1)), From(Steps("steps-at-from"), Connector, from),
            From(Steps("steps-at-to"), Connector, to), From(Steps("late"), Connector, Stamp.AddHours(3)),
            From(Steps("early"), Connector, Stamp.AddHours(-3)), From(Steps("their-steps"), "uploader"),
            From(FromTreatment("exercise-treatment"), Connector),
            Sleep("sleep", ActivityStateSpanMapper.StoredSleepSessionSource));
        await StoreAsync(_otherTenant, From(Heart("other-tenant"), Connector));

        var stored = await Keys(_tenant).GetStoredFromSourceAsync(Connector, from, to);

        stored.Should().BeEquivalentTo(new Dictionary<string, DateTime>
        {
            ["span"] = Stamp,
            ["span-at-from"] = from,
            ["span-at-to"] = to,
            ["heart"] = Stamp.AddHours(-1),
            ["heart-at-from"] = from,
            ["heart-at-to"] = to,
            ["steps"] = Stamp.AddHours(1),
            ["steps-at-from"] = from,
            ["steps-at-to"] = to,
        }, "the window includes both ends; a treatment's exercise span, another source's row and a sleep session are no activity of this source");
    }

    [Fact]
    public async Task AnIdStoredInSeveralTablesIsStoredOnce()
    {
        await StoreAsync(_tenant, From(Span("both"), Connector), From(Heart("both"), Connector, Stamp.AddMinutes(5)));

        var stored = await Keys(_tenant).GetStoredFromSourceAsync(Connector, Stamp.AddHours(-1), Stamp.AddHours(1));

        stored.Should().ContainSingle().Which.Key.Should().Be("both");
    }

    [Fact]
    public async Task FingerprintsAreReadAndStampedForTheSourcesActivitiesOnly()
    {
        await StoreAsync(_tenant,
            From(Span("id"), Connector, fingerprint: "old"), From(Heart("id"), Connector), From(Steps("id"), Connector),
            From(Heart("id"), "uploader", fingerprint: "theirs"), From(FromTreatment("treatment"), Connector));
        await StoreAsync(_otherTenant, From(Heart("id"), Connector));
        var keys = Keys(_tenant);

        (await keys.GetFingerprintsFromSourceAsync(Connector, ["id", "treatment", "absent"])).Should().ContainSingle()
            .Which.Value.Should().BeEquivalentTo(["old", null, null]);

        await keys.StampUnfingerprintedAsync(Connector, new Dictionary<string, string> { ["id"] = "new", ["treatment"] = "new" });

        await using var db = _db.CreateContext(_tenant);
        (await db.StateSpans.Where(s => s.MetadataJson == null).Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("old");
        (await db.StateSpans.Where(s => s.MetadataJson != null).Select(s => s.UpstreamFingerprint).ToListAsync())
            .Should().Equal([(string?)null], "a treatment's exercise span is the treatment's to fingerprint");
        (await db.HeartRates.Select(h => new { h.DataSource, h.UpstreamFingerprint }).ToListAsync())
            .Should().BeEquivalentTo([new { DataSource = (string?)Connector, UpstreamFingerprint = (string?)"new" },
                new { DataSource = (string?)"uploader", UpstreamFingerprint = (string?)"theirs" }]);
        (await db.StepCounts.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("new");
        await using var other = _db.CreateContext(_otherTenant);
        (await other.HeartRates.Select(h => h.UpstreamFingerprint).ToListAsync()).Should().Equal([(string?)null]);
    }

    [Fact]
    public async Task ADeleteRemovesTheSourcesActivitiesUnderTheIdsAsASystemSweep()
    {
        await StoreAsync(_tenant,
            From(Span("gone"), Connector), From(Heart("gone"), Connector), From(Steps("gone"), Connector),
            From(Span("kept-span"), Connector), From(Heart("kept"), Connector), From(Heart("gone"), "uploader"),
            From(Span("their-gone"), "uploader"), From(FromTreatment("gone-treatment"), Connector));
        await StoreAsync(_otherTenant, From(Heart("gone"), Connector));
        var legacyReads = new Mock<ILegacyReadCacheInvalidation>();

        var deleted = await new DecomposedActivityKeys(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)), legacyReads.Object)
            .DeleteFromSourceAsync(Connector, new HashSet<string> { "gone", "gone-treatment", "their-gone" });

        deleted.Should().BeEquivalentTo(["gone"]);
        await using var db = _db.CreateContext(_tenant);
        (await db.HeartRates.Select(h => h.OriginalId + "/" + h.DataSource).ToListAsync())
            .Should().BeEquivalentTo(["kept/" + Connector, "gone/uploader"]);
        (await db.StepCounts.CountAsync()).Should().Be(0);
        (await db.StateSpans.Select(s => s.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["kept-span", "their-gone", "gone-treatment"]);
        legacyReads.Verify(l => l.WrittenAsync(It.Is<IReadOnlyCollection<Type>>(t =>
            t.Count == 3 && t.Contains(typeof(StateSpan)) && t.Contains(typeof(HeartRate)) && t.Contains(typeof(StepCount)))), Times.Once);
        (await Keys(_tenant).GetHeldLegacyIdsAsync(["gone"])).DeletedByUser.Should().BeEmpty(
            "a source's delete is a sweep, so the activity may be written again");
        await using var other = _db.CreateContext(_otherTenant);
        (await other.HeartRates.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task AnActivityEditedInNocturneIsDeletedWithEverythingMadeFromIt()
    {
        await StoreAsync(_tenant,
            From(Span("edited"), Connector, fingerprint: "fp"), From(Heart("edited"), Connector, fingerprint: "fp"),
            From(Steps("edited"), Connector, fingerprint: "fp"));
        await using (var edit = _db.CreateContext(_tenant))
        {
            foreach (var span in edit.StateSpans)
                (span.State, span.UpstreamFingerprint) = ("edited", null);
            foreach (var heart in edit.HeartRates)
                (heart.Bpm, heart.UpstreamFingerprint) = (99, null);
            foreach (var steps in edit.StepCounts)
                (steps.Metric, steps.UpstreamFingerprint) = (1200, null);
            await edit.SaveChangesAsync();
        }
        var keys = Keys(_tenant);

        (await keys.GetStoredFromSourceAsync(Connector, Stamp.AddHours(-1), Stamp.AddHours(1))).Keys.Should().Equal("edited");
        var deleted = await keys.DeleteFromSourceAsync(Connector, new HashSet<string> { "edited" });

        deleted.Should().Equal(["edited"], "a person's edit does not keep an activity the source no longer has");
        await using var db = _db.CreateContext(_tenant);
        (await db.StateSpans.CountAsync()).Should().Be(0);
        (await db.HeartRates.CountAsync()).Should().Be(0);
        (await db.StepCounts.CountAsync()).Should().Be(0);
        (await keys.GetHeldLegacyIdsAsync(["edited"])).Held.Should().BeEmpty(
            "the delete is a sweep, so it leaves no user tombstone to block the activity coming back");
    }

    [Fact]
    public async Task ADeleteReturnsAnIdHeldByOnlyOneTable()
    {
        await StoreAsync(_tenant, From(Span("span-only"), Connector), From(Heart("heart-only"), Connector), From(Steps("steps-only"), Connector));

        var deleted = await Keys(_tenant).DeleteFromSourceAsync(Connector, new HashSet<string> { "span-only", "heart-only", "steps-only" });

        deleted.Should().BeEquivalentTo(["span-only", "heart-only", "steps-only"]);
    }

    [Fact]
    public async Task ADeleteReportsOnlyTheTablesItWrote()
    {
        await StoreAsync(_tenant, From(Heart("gone"), Connector), From(Span("kept"), Connector));
        var legacyReads = new Mock<ILegacyReadCacheInvalidation>();
        var keys = new DecomposedActivityKeys(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)), legacyReads.Object);

        await keys.DeleteFromSourceAsync(Connector, new HashSet<string> { "gone" });
        await keys.DeleteFromSourceAsync(Connector, new HashSet<string> { "absent" });

        legacyReads.Verify(l => l.WrittenAsync(It.Is<IReadOnlyCollection<Type>>(t => t.SequenceEqual(new[] { typeof(HeartRate) }))), Times.Once);
        legacyReads.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ADeleteOfNoIdsDeletesNothing()
    {
        await StoreAsync(_tenant, From(Heart("kept"), Connector));

        (await Keys(_tenant).DeleteFromSourceAsync(Connector, new HashSet<string>())).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeleteThatFailsOnALaterTableDeletesNothing()
    {
        using var failing = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "site", new FailsTheStepCountDelete());
        await using (var seed = failing.CreateContext(_tenant))
        {
            foreach (var row in new ITenantScoped[] { From(Span("gone"), Connector), From(Heart("gone"), Connector), From(Steps("gone"), Connector) })
            {
                row.TenantId = _tenant;
                seed.Add(row);
            }

            await seed.SaveChangesAsync();
        }

        var delete = () => new DecomposedActivityKeys(new TestNocturneDbContextFactory(failing.CreateContext(_tenant)))
            .DeleteFromSourceAsync(Connector, new HashSet<string> { "gone" });

        await delete.Should().ThrowAsync<InvalidOperationException>();
        await using var db = failing.CreateContext(_tenant);
        (await db.StateSpans.CountAsync()).Should().Be(1, "the span's delete is rolled back with the step count's");
        (await db.HeartRates.CountAsync()).Should().Be(1);
        (await db.StepCounts.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ADeleteByAnAttributedActorNamesTheSourceAndIdsItWasIssuedFor()
    {
        await StoreAsync(_tenant, From(Span("gone"), Connector), From(Heart("gone"), Connector));
        var actor = new TestAuditActor { SubjectId = Guid.CreateVersion7(), SubjectName = "owner", AuthType = "SessionCookie" };

        await new DecomposedActivityKeys(new TestNocturneDbContextFactory(_db.CreateContext(_tenant).ActingAs(actor)))
            .DeleteFromSourceAsync(Connector, new HashSet<string> { "gone" });

        await using var db = _db.CreateContext(_tenant);
        var summaries = await db.Set<MutationAuditLogEntity>().Where(l => l.Action == "bulk_delete").ToListAsync();
        summaries.Should().HaveCount(2);
        summaries.Select(l => JsonDocument.Parse(l.ChangesJson!).RootElement.GetProperty("scope").GetString())
            .Should().AllBe($"data_source={Connector};legacy_id=gone");
    }

    /// <summary>Fails the soft delete of step counts, the last of the three tables a delete sweeps.</summary>
    private sealed class FailsTheStepCountDelete : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Deletes(command) ? throw new InvalidOperationException("step counts unavailable")
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            Deletes(command) ? throw new InvalidOperationException("step counts unavailable")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

        private static bool Deletes(DbCommand command) =>
            command.CommandText.Contains("UPDATE \"step_counts\"", StringComparison.Ordinal);
    }
}
