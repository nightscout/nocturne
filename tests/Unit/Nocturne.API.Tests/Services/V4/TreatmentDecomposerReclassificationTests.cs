using System.Text.Json;
using Nocturne.API.Tests.TestDoubles;
using Castle.DynamicProxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A treatment re-uploaded under its id with a different classification loses the rows its earlier
/// upload wrote to tables it no longer writes, and keeps every row it still writes.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerReclassificationTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly AuditContext _audit = new()
    {
        SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        SubjectName = "owner@example.com",
        AuthType = "SessionCookie",
    };
    private readonly IDuplicateLinker _dedup = Mock.Of<IDuplicateLinker>();
    private readonly Mock<IStateSpanService> _stateSpans = new Mock<IStateSpanService>().AnswersBatchFormsPerSpan();
    private readonly RecordingLegacyReads _legacyReads = new();
    private readonly RecordingRecordChangeSubscriber _published = new();
    private readonly StatementRecorder _statements = new();

    public TreatmentDecomposerReclassificationTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", _statements);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);

        _stateSpans
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) =>
            {
                StoreSpan(span);
                return span;
            });
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private void StoreSpan(StateSpan span)
    {
        var entity = _context.StateSpans.SingleOrDefault(s => s.LegacyId == span.OriginalId);
        if (entity is null)
        {
            entity = StateSpanMapper.ToEntity(span);
            entity.Id = Guid.CreateVersion7();
            entity.TenantId = TenantId;
            _context.StateSpans.Add(entity);
        }
        else
        {
            StateSpanMapper.UpdateEntity(entity, span);
            (entity.EndTimestamp, entity.SupersededById) = (span.EndTimestamp, null);
        }

        _context.SaveChanges();
        _context.Entry(entity).State = EntityState.Detached;
    }

    private TreatmentDecomposer Decomposer() =>
        TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit, stateSpans: _stateSpans.Object, changes: _legacyReads.AsRecordChanges(_published));

    private Task DecomposeAsync(Treatment treatment) => Decomposer().DecomposeOneAsync(treatment, WriteOrigin.Live);

    private static Treatment PlainNote() => new()
    {
        Id = "aaps-1", EventType = "Note", Mills = At, Notes = "Rhys (110%,1h)", EnteredBy = "openaps://AndroidAPS",
    };

    private static Treatment EffectiveSwitch() => new()
    {
        Id = "aaps-1",
        EventType = "Note",
        Mills = At,
        Notes = "Rhys (110%,1h)",
        EnteredBy = "openaps://AndroidAPS",
        ProfileJson = """{"units":"mmol","dia":5,"basal":[{"time":"00:00","timeAsSeconds":0,"value":0.88}]}""",
        OriginalProfileName = "Rhys",
        OriginalCustomizedName = "Rhys (110%,1h)",
        OriginalTimeshift = 3_600_000,
        OriginalPercentage = 110,
        OriginalDuration = 0,
        OriginalEnd = At,
    };

    private static Treatment BolusWizard(double? carbs, string? notes = null) => new()
    {
        Id = "wizard-1",
        EventType = "Bolus Wizard",
        Mills = At,
        Insulin = 4,
        Carbs = carbs,
        Notes = notes,
        BolusCalculatorResult = """{"carbs":40,"totalInsulin":4}""",
    };

    private async Task<int> DeletedRowsAsync() =>
        await _context.Boluses.IgnoreQueryFilters().CountAsync(e => e.DeletedAt != null)
        + await _context.CarbIntakes.IgnoreQueryFilters().CountAsync(e => e.DeletedAt != null)
        + await _context.Notes.IgnoreQueryFilters().CountAsync(e => e.DeletedAt != null)
        + await _context.BolusCalculations.IgnoreQueryFilters().CountAsync(e => e.DeletedAt != null)
        + await _context.StateSpans.IgnoreQueryFilters().CountAsync(e => e.DeletedAt != null);

    [Fact]
    public async Task A_note_reuploaded_as_an_effective_profile_switch_becomes_the_activation_alone()
    {
        await DecomposeAsync(PlainNote());
        (await _context.Notes.CountAsync()).Should().Be(1);

        await DecomposeAsync(EffectiveSwitch());

        (await _context.Notes.CountAsync()).Should().Be(0, "the note it was first read as is no longer the treatment");
        var activation = await _context.ProfileActivations.AsNoTracking().SingleAsync(a => a.LegacyId == "aaps-1");
        activation.Phase.Should().Be(nameof(Nocturne.Core.Models.V4.ProfileActivationPhase.Effective));
        activation.DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_drop_that_fails_in_one_table_drops_from_none_and_a_resend_drops_them_all()
    {
        await DecomposeAsync(PlainNote());
        StoreSpan(new StateSpan
        {
            OriginalId = "aaps-1",
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        _statements.FailOn(s => s.StartsWith("UPDATE \"state_spans\"", StringComparison.Ordinal));
        _legacyReads.Models.Clear();

        var reupload = () => DecomposeAsync(Reclassified("aaps-1"));

        await reupload.Should().ThrowAsync<InvalidOperationException>();
        (await _context.Notes.CountAsync()).Should().Be(1, "the note goes only with the span");
        (await _context.StateSpans.CountAsync()).Should().Be(1);
        (await _context.Boluses.CountAsync()).Should().Be(1, "the replacement was stored before the drop");
        _legacyReads.Models.Should().NotContain([typeof(Nocturne.Core.Models.V4.Note), typeof(StateSpan)], "no drop committed");

        await DecomposeAsync(Reclassified("aaps-1"));

        (await _context.Notes.CountAsync()).Should().Be(0);
        (await _context.StateSpans.CountAsync()).Should().Be(0);
        (await _context.Boluses.CountAsync()).Should().Be(1);
        _legacyReads.Models.Should().Contain([typeof(Nocturne.Core.Models.V4.Note), typeof(StateSpan)]);
    }

    [Fact]
    public async Task A_retype_whose_write_fails_keeps_what_the_treatment_held()
    {
        await DecomposeAsync(PlainNote());
        _statements.FailOn(s => s.Contains("INSERT INTO \"boluses\"", StringComparison.Ordinal));
        _published.Batches.Clear();

        var reupload = () => DecomposeAsync(Reclassified("aaps-1"));

        await reupload.Should().ThrowAsync<Exception>();
        (await DeletedRowsAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(1);
        _published.Batches.Should().BeEmpty();
    }

    /// <summary>The half that was to take the meal's carbs over is refused, so the meal keeps them.</summary>
    [Fact]
    public async Task A_split_whose_carbs_are_refused_leaves_the_meal_its_carbs()
    {
        await DecomposeAsync(new Treatment { Id = "meal-1", EventType = "Meal Bolus", Mills = At, Insulin = 2, Carbs = 30 });
        var carbs = new ProxyGenerator().CreateInterfaceProxyWithTarget<ICarbIntakeRepository>(
            new CarbIntakeRepository(_factory, _dedup, _audit, NullLogger<CarbIntakeRepository>.Instance), new Refuses(nameof(ICarbIntakeRepository.BulkUpsertReplacingAsync)));
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit, stateSpans: _stateSpans.Object, carbIntakes: carbs);

        var result = await decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "meal-1", EventType = "Meal Bolus", Mills = At, Insulin = 3 },
            new Treatment { Id = "meal-1-carbs", PreBolusMealId = "meal-1", EventType = "Meal Bolus", Mills = At + 900_000, Carbs = 30 },
        ], WriteOrigin.Live);

        result.Rejected.Keys.Should().Equal(1);
        _context.ChangeTracker.Clear();
        (await _context.Boluses.SingleAsync()).Insulin.Should().Be(3);
        (await _context.CarbIntakes.SingleAsync()).LegacyId.Should().Be("meal-1");
    }

    private sealed class Refuses(string method) : Castle.DynamicProxy.IInterceptor
    {
        public void Intercept(Castle.DynamicProxy.IInvocation invocation)
        {
            if (invocation.Method.Name == method)
                throw new DbUpdateException(
                    "refused", new PostgresException("value too long for type character varying(255)", "ERROR", "ERROR", "22001"));

            invocation.Proceed();
        }
    }

    [Fact]
    public async Task Reclassified_spans_are_dropped_with_their_copies_and_supersession_and_recorded_in_one_system_summary()
    {
        var copyOfFirst = SeedSpan("copy-of-first", "other-source");
        var first = SeedSpan("span-1");
        var second = SeedSpan("span-2");
        var survivor = SeedSpan("unrelated");
        var pointsAtFirst = SeedSpan("points-at-first", supersededBy: first.Id);
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(Link(canonical, first.Id, isPrimary: true), Link(canonical, copyOfFirst.Id, isPrimary: false));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        _legacyReads.Models.Clear();

        await Decomposer().DecomposeBatchAsync(
            [Reclassified("span-1"), Reclassified("span-2")], WriteOrigin.Live);

        var spans = await _context.StateSpans.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(s => s.Id);
        var deletedByUser = await _context.StateSpans.IgnoreQueryFilters()
            .CountAsync(s => s.DeletedAt != null && EF.Property<bool>(s, "DeletedByUser"));
        spans[first.Id].DeletedAt.Should().NotBeNull();
        spans[second.Id].DeletedAt.Should().NotBeNull();
        spans[copyOfFirst.Id].DeletedAt.Should().NotBeNull("every copy in a dropped span's duplicate group goes with it");
        deletedByUser.Should().Be(0, "a reclassification is not the user deleting the span");
        spans[survivor.Id].DeletedAt.Should().BeNull();
        spans[pointsAtFirst.Id].DeletedAt.Should().BeNull();
        spans[pointsAtFirst.Id].SupersededById.Should().BeNull("a live span no longer points at a deleted one");
        var audit = (await _context.MutationAuditLog.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        audit.Action.Should().Be("bulk_delete", "the drop is system-attributed, so it writes no row per span");
        audit.ActorSubjectId.Should().BeNull();
        audit.ChangesJson.Should().Contain("\"count\":3").And.Contain("\"scope\":\"treatment_reclassified\"");
        _legacyReads.Models.Should().Contain(typeof(StateSpan));
    }

    /// <summary>A dropped site change is announced, so a site-age rule waiting on it is evaluated.</summary>
    [Theory]
    [InlineData("Note", typeof(Nocturne.Core.Models.V4.Note))]
    [InlineData("Site Change", typeof(Nocturne.Core.Models.V4.DeviceEvent))]
    public async Task A_reclassification_announces_the_records_it_dropped_once(string eventType, Type dropped)
    {
        await DecomposeAsync(new Treatment
        {
            Id = "aaps-1", EventType = eventType, Mills = At, Notes = "Rhys (110%,1h)", EnteredBy = "openaps://AndroidAPS",
        });
        _published.Batches.Clear();

        await DecomposeAsync(new Treatment { Id = "aaps-1", EventType = "Correction Bolus", Mills = At, Insulin = 1 });

        _published.Batches.Should().ContainSingle(batch =>
            batch.Changes.Any(c => c.RecordType == dropped && c.Origin == WriteOrigin.Live && c.Deleted.Count == 1),
            "the dropped record is announced apart from the bolus the repository announces itself");
    }

    [Fact]
    public async Task Dropping_the_spans_of_a_batch_costs_the_statements_of_dropping_one()
    {
        var one = await SpanDropStatementsAsync(1);
        var many = await SpanDropStatementsAsync(30);

        many.Should().Be(one, "the spans a batch reclassifies are dropped as one set");
        one.Should().BeGreaterThan(0);
    }

    private async Task<int> SpanDropStatementsAsync(int count)
    {
        var ids = Enumerable.Range(0, count).Select(i => $"batch-{count}-{i}").ToList();
        foreach (var id in ids)
            SeedSpan(id);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        _statements.Clear();

        await Decomposer().DecomposeBatchAsync([.. ids.Select(Reclassified)], WriteOrigin.Live);
        var statements = _statements.All.Count(s => s.Contains("\"state_spans\"") || s.Contains("\"linked_records\""));

        (await _context.StateSpans.IgnoreQueryFilters().AsNoTracking()
                .Where(s => ids.Contains(s.LegacyId!) && s.DeletedAt == null).CountAsync())
            .Should().Be(0, "every reclassified span is dropped");
        return statements;
    }

    private StateSpanEntity SeedSpan(string originalId, string source = "aaps", Guid? supersededBy = null)
    {
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = originalId, Source = source,
            Category = nameof(StateSpanCategory.Override), State = "Custom",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            SupersededById = supersededBy,
        };
        _context.StateSpans.Add(span);
        return span;
    }

    private static LinkedRecordEntity Link(
        Guid canonical, Guid recordId, bool isPrimary, RecordType type = RecordType.StateSpan) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = TenantId, CanonicalId = canonical,
        RecordType = RecordTypeKeys.Key(type), RecordId = recordId,
        SourceTimestamp = At, DataSource = "aaps", IsPrimary = isPrimary, SysCreatedAt = DateTime.UtcNow,
    };

    private async Task LinkAsync(RecordType type, Guid primary, params Guid[] copies)
    {
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(
            [Link(canonical, primary, isPrimary: true, type), .. copies.Select(copy => Link(canonical, copy, isPrimary: false, type))]);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static Treatment Dose(string id, string source, double insulin = 1.5) =>
        new() { Id = id, EventType = "Correction Bolus", Mills = At, Insulin = insulin, DataSource = source };

    private static Treatment Carbs(string id, string source, string? syncIdentifier = null, double grams = 40) =>
        new() { Id = id, EventType = "Carb Correction", Mills = At, Carbs = grams, DataSource = source, SyncIdentifier = syncIdentifier };

    private static Treatment RetypedNote(string id) =>
        new() { Id = id, EventType = "Note", Mills = At, Notes = "re-typed", DataSource = "aaps" };

    private Task<Guid> BolusIdAsync(string legacyId) =>
        _context.Boluses.AsNoTracking().Where(b => b.LegacyId == legacyId).Select(b => b.Id).SingleAsync();

    /// <summary>The bolus of a meal whose carbs a connector stored under <paramref name="carbsKey"/>, in its group.</summary>
    private async Task<Guid> SeedKeyedApartMealAsync(
        string bolusKey, string carbsKey, string? carbsSync = null, bool carbsSent = false, bool onlyFat = false)
    {
        var (group, carbsId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = bolusKey, DataSource = "loop",
            Timestamp = at, Insulin = 3, CorrelationId = group,
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = carbsId, TenantId = TenantId, LegacyId = carbsKey, DataSource = "loop", SyncIdentifier = carbsSync,
            Timestamp = at, Carbs = onlyFat ? 0 : 40, FatGrams = onlyFat ? 12 : null, CorrelationId = group,
            WrittenLive = carbsSent,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return carbsId;
    }

    private static readonly Guid Grant = Guid.Parse("00000000-0000-0000-0000-0000000000bb");

    private void SendWith(Guid grant) => (_audit.AuthType, _audit.TokenId) = ("DirectGrant", grant);

    /// <summary>Makes <paramref name="writer"/> the credential that wrote every carb intake stored.</summary>
    private Task CarbsWrittenByAsync(Guid? writer) =>
        _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.WriterGrantId, writer));

    /// <summary>Adds carbs with no legacy id to the group of the only meal stored.</summary>
    private async Task<Guid> AddUnkeyedCarbsAsync(double grams)
    {
        var (id, group) = (Guid.CreateVersion7(), await _context.Boluses.AsNoTracking().Select(b => b.CorrelationId).SingleAsync());
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = id, TenantId = TenantId, DataSource = "loop", Carbs = grams, CorrelationId = group,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    /// <summary>The meal of <see cref="SeedKeyedApartMealAsync"/>, re-sent with no carbs.</summary>
    private static Treatment InsulinAlone(string bolusKey) =>
        new() { Id = bolusKey, EventType = "Meal Bolus", Mills = At, Insulin = 3, DataSource = "loop" };

    [Theory]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public async Task A_retype_leaves_a_linked_dose_the_same_batch_sends_again(double insulin)
    {
        await DecomposeAsync(Dose("retyped", "aaps"));
        await DecomposeAsync(Dose("other", "loop"));
        var other = await BolusIdAsync("other");
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("retyped"), other);

        await Decomposer().DecomposeBatchAsync([RetypedNote("retyped"), Dose("other", "loop", insulin)], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var kept = await _context.Boluses.AsNoTracking().SingleAsync();
        (kept.Id, kept.Insulin).Should().Be((other, insulin));
        (await _context.LinkedRecords.AsNoTracking().Where(l => l.RecordId == other).Select(l => l.IsPrimary).SingleAsync())
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_resend_after_a_failed_drop_leaves_the_linked_dose_the_first_attempt_stored()
    {
        await DecomposeAsync(Dose("retyped", "aaps"));
        Treatment[] Batch() => [RetypedNote("retyped"), Dose("other", "loop")];
        _statements.FailOn(s => s.StartsWith("UPDATE \"boluses\"", StringComparison.Ordinal));
        var first = () => Decomposer().DecomposeBatchAsync(Batch(), WriteOrigin.Live);
        await first.Should().ThrowAsync<InvalidOperationException>();
        _context.ChangeTracker.Clear();
        var other = await BolusIdAsync("other");
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("retyped"), other);

        await Decomposer().DecomposeBatchAsync(Batch(), WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().SingleAsync()).Id.Should().Be(other);
    }

    private static Treatment RetypedTempBasal(string id) =>
        new() { Id = id, EventType = "Temp Basal", Mills = At, Rate = 1.2, Absolute = 1.2, Duration = 30, DataSource = "loop" };

    /// <summary>A decomposer over a store that refuses every temp basal for its data.</summary>
    private TreatmentDecomposer RefusingTempBasals() => TreatmentDecomposerDoubles.Stored(
        _factory, _dedup, _audit, stateSpans: _stateSpans.Object,
        tempBasal: new ProxyGenerator().CreateInterfaceProxyWithTarget<ITempBasalRepository>(
            new TempBasalRepository(_factory, _dedup, _audit, NullLogger<TempBasalRepository>.Instance),
            new Refuses(nameof(ITempBasalRepository.BulkUpsertAsync))));

    /// <summary>Three copies of one dose, each from its own source, the first leading their group.</summary>
    private async Task StoreLinkedDosesAsync(string first, string second, string third)
    {
        await DecomposeAsync(Dose(first, "aaps"));
        await DecomposeAsync(Dose(second, "loop"));
        await DecomposeAsync(Dose(third, "xdrip"));
        await LinkAsync(RecordType.Bolus, await BolusIdAsync(first), await BolusIdAsync(second), await BolusIdAsync(third));
    }

    /// <summary>A source that answers each question by <paramref name="holds"/>, and keeps the ids it was asked for.</summary>
    private static (IDisposable Scope, List<StoredCopy> Asked) Source(Func<StoredCopy, bool> holds)
    {
        var asked = new List<StoredCopy>();
        return (ServedRecords.Open((record, _) =>
        {
            var copy = record.Should().BeOfType<StoredCopy>().Subject;
            asked.Add(copy);
            return Task.FromResult(holds(copy));
        }), asked);
    }

    private async Task<List<string?>> LiveBolusesAsync()
    {
        _context.ChangeTracker.Clear();
        return await _context.Boluses.AsNoTracking().Select(b => b.LegacyId).ToListAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_no_batch_document_names_outlives_a_retype_only_when_the_source_still_holds_it(bool held)
    {
        await DecomposeAsync(Dose("retyped", "aaps"));
        await DecomposeAsync(Dose("other", "loop"));
        var other = await BolusIdAsync("other");
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("retyped"), other);

        var (scope, asked) = Source(_ => held);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        var question = asked.Should().ContainSingle().Subject;
        (question.LegacyId, question.RecordId, question.Retyped.Id).Should().Be(("other", other, "retyped"));
        new DateTimeOffset(DateTime.SpecifyKind(question.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds().Should().Be(At);
        question.IsHeldBy(Dose("other", "loop", insulin: 9)).Should().BeTrue();
        question.IsHeldBy(Carbs("other", "loop")).Should().BeFalse();
        question.IsHeldBy(RetypedNote("other")).Should().BeFalse();
        string[] kept = held ? ["other"] : [];
        (await LiveBolusesAsync()).Should().Equal(kept);
        if (held)
            (await _context.LinkedRecords.AsNoTracking().Where(l => l.RecordId == other).Select(l => l.IsPrimary).SingleAsync())
                .Should().BeTrue();
    }

    [Fact]
    public async Task A_copy_with_no_legacy_id_is_asked_for_by_its_own_id()
    {
        await DecomposeAsync(Dose("retyped", "aaps"));
        await DecomposeAsync(Dose("other", "loop"));
        var other = await BolusIdAsync("other");
        await _context.Boluses.Where(b => b.Id == other).ExecuteUpdateAsync(u => u.SetProperty(b => b.LegacyId, (string?)null));
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("retyped"), other);

        var (scope, asked) = Source(_ => true);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        asked.Should().ContainSingle().Which.LegacyId.Should().Be(other.ToString());
        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().SingleAsync()).Id.Should().Be(other);
    }

    [Fact]
    public async Task One_copy_the_source_holds_spares_the_rest_of_its_group_without_another_question()
    {
        await StoreLinkedDosesAsync("retyped", "second", "third");

        var (scope, asked) = Source(_ => true);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        asked.Should().ContainSingle();
        (await LiveBolusesAsync()).Should().BeEquivalentTo("second", "third");
    }

    [Fact]
    public async Task Every_copy_of_a_group_is_asked_for_until_the_source_holds_one()
    {
        await StoreLinkedDosesAsync("retyped", "second", "third");

        var (scope, asked) = Source(_ => false);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        asked.Select(c => c.LegacyId).Should().BeEquivalentTo("second", "third");
        (await LiveBolusesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_copy_the_batch_deletes_as_invalid_is_not_asked_for_and_spares_no_other()
    {
        await StoreLinkedDosesAsync("retyped", "invalid", "third");
        var invalid = Dose("invalid", "loop");
        invalid.IsValid = false;

        var (scope, asked) = Source(_ => true);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped"), invalid], WriteOrigin.Live);

        asked.Select(c => c.LegacyId).Should().Equal("third");
        (await LiveBolusesAsync()).Should().Equal("third");
    }

    [Fact]
    public async Task A_source_is_asked_nothing_for_a_copy_the_batch_sends_a_retype_without_copies_or_an_edit_in_place()
    {
        await StoreLinkedDosesAsync("retyped", "second", "third");
        await DecomposeAsync(Dose("alone", "aaps"));
        await DecomposeAsync(Dose("edited", "aaps"));
        await DecomposeAsync(Dose("its-copy", "loop"));
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("edited"), await BolusIdAsync("its-copy"));

        var (scope, asked) = Source(_ => true);
        using (scope)
            await Decomposer().DecomposeBatchAsync(
                [RetypedNote("retyped"), Dose("second", "loop"), RetypedNote("alone"), Dose("edited", "aaps", insulin: 2)],
                WriteOrigin.Live);

        asked.Should().BeEmpty();
        (await LiveBolusesAsync()).Should().BeEquivalentTo("second", "third", "edited", "its-copy");
    }

    [Fact]
    public async Task A_batch_whose_source_does_not_answer_for_a_copy_writes_and_deletes_nothing()
    {
        await StoreLinkedDosesAsync("retyped", "second", "third");
        await DecomposeAsync(Dose("invalid", "aaps"));
        var invalid = Dose("invalid", "aaps");
        invalid.IsValid = false;

        using (ServedRecords.Open((_, _) => throw new RecordUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: false)))
        {
            var write = () => Decomposer().DecomposeBatchAsync(
                [invalid, RetypedNote("retyped"), Dose("new", "aaps")], WriteOrigin.Live);
            await write.Should().ThrowAsync<RecordUnansweredException>();
        }

        (await LiveBolusesAsync()).Should().BeEquivalentTo("retyped", "second", "third", "invalid");
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_of_a_retyped_span_outlives_it_only_when_the_source_still_holds_it(bool held)
    {
        var (retyped, copy) = (SeedSpan("retyped"), SeedSpan("other", source: "loop"));
        await LinkAsync(RecordType.StateSpan, retyped.Id, copy.Id);

        var (scope, asked) = Source(_ => held);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        var question = asked.Should().ContainSingle().Subject;
        question.LegacyId.Should().Be("other");
        question.IsHeldBy(new Treatment { EventType = "Temporary Override", Mills = At, Duration = 60 }).Should().BeTrue();
        question.IsHeldBy(RetypedNote("other")).Should().BeFalse();
        _context.ChangeTracker.Clear();
        string[] kept = held ? ["other"] : [];
        (await _context.StateSpans.AsNoTracking().Select(s => s.LegacyId).ToListAsync()).Should().Equal(kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_of_the_carbs_a_meal_lost_outlives_them_only_when_the_source_still_holds_it(bool held)
    {
        var carbs = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await DecomposeAsync(Carbs("other", "aaps"));
        var copy = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "other").Select(c => c.Id).SingleAsync();
        await LinkAsync(RecordType.CarbIntake, carbs, copy);

        using (ServedRecords.Open((record, _) => Task.FromResult(held && record is StoredCopy)))
            await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        string[] kept = held ? ["other"] : [];
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.LegacyId).ToListAsync()).Should().Equal(kept);
    }

    /// <summary>The note is dropped before the temp basal is written, and the temp basal's dose after it.</summary>
    [Fact]
    public async Task Linked_doses_retyped_across_both_drops_leave_no_copy_of_the_dose()
    {
        await StoreLinkedDosesAsync("to-note", "to-temp-basal", "unsent");

        await Decomposer().DecomposeBatchAsync([RetypedNote("to-note"), RetypedTempBasal("to-temp-basal")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(1);
        (await _context.TempBasals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_refused_retype_of_a_linked_dose_keeps_it_until_a_resend_is_accepted()
    {
        await StoreLinkedDosesAsync("to-note", "to-temp-basal", "unsent");
        Treatment[] Batch() => [RetypedNote("to-note"), RetypedTempBasal("to-temp-basal")];

        var result = await RefusingTempBasals().DecomposeBatchAsync(Batch(), WriteOrigin.Live);

        result.Rejected.Keys.Should().Equal(1);
        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().Select(b => b.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["to-temp-basal", "unsent"]);

        await Decomposer().DecomposeBatchAsync(Batch(), WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.Boluses.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_dose_retyped_to_a_span_the_store_refuses_stays()
    {
        await DecomposeAsync(Dose("retyped", "loop"));
        _stateSpans
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HistoryClampRefusalException());

        var result = await Decomposer().DecomposeBatchAsync(
            [new Treatment { Id = "retyped", EventType = "Temporary Override", Mills = At, Duration = 60, DataSource = "loop" }],
            WriteOrigin.Live);

        result.Rejected.Keys.Should().Equal(0);
        (await LiveBolusesAsync()).Should().Equal("retyped");
    }

    [Fact]
    public async Task Carbs_that_take_over_a_row_leave_the_linked_carbs_of_a_retype_refused_later()
    {
        await DecomposeAsync(Carbs("taken-over", "aaps", "sync-1"));
        await DecomposeAsync(Carbs("refused", "loop"));
        var ids = await _context.CarbIntakes.AsNoTracking().ToDictionaryAsync(c => c.LegacyId!, c => c.Id);
        await LinkAsync(RecordType.CarbIntake, ids["taken-over"], ids["refused"]);

        var result = await RefusingTempBasals().DecomposeBatchAsync(
            [RetypedNote("taken-over"), Carbs("new-carbs", "aaps", "sync-1"), RetypedTempBasal("refused")], WriteOrigin.Live);

        result.Rejected.Keys.Should().Equal(2);
        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["new-carbs", "refused"]);
    }

    /// <summary>The source still serves carbs it echoes, though it serves their meal with none.</summary>
    [Fact]
    public async Task Meal_carbs_keyed_apart_and_echoed_in_the_same_pull_stay()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs", carbsSent: true);

        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync(
                [InsulinAlone("meal-keyed"), Carbs("meal-keyed-carbs", DataSources.NightscoutConnector)], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("meal-keyed-carbs");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Meal_carbs_keyed_apart_that_no_batch_document_names_stay_only_when_the_source_still_serves_them(bool served)
    {
        var carbsId = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var asked = new List<StoredMealCarbs>();

        using (ServedRecords.Open((carbs, _) =>
        {
            asked.Add((StoredMealCarbs)carbs);
            return Task.FromResult(served);
        }))
            await Decomposer().DecomposeBatchAsync([Dose("other", "loop"), InsulinAlone("meal-keyed")], WriteOrigin.Live);

        var question = asked.Should().ContainSingle().Subject;
        (question.LegacyId, question.RecordId, question.Meal.Id).Should().Be(("meal-keyed-carbs", carbsId, "meal-keyed"));
        new DateTimeOffset(DateTime.SpecifyKind(question.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds().Should().Be(At);
        _context.ChangeTracker.Clear();
        Guid[] kept = served ? [carbsId] : [];
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).ToListAsync()).Should().Equal(kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_source_is_told_whether_the_stored_record_of_a_meal_has_carbs(bool onlyFat)
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs", onlyFat: onlyFat);
        var asked = new List<StoredMealCarbs>();

        using (ServedRecords.Open((carbs, _) =>
        {
            asked.Add((StoredMealCarbs)carbs);
            return Task.FromResult(true);
        }))
            await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);

        asked.Should().ContainSingle().Which.HasCarbs.Should().Be(!onlyFat);
    }

    [Fact]
    public async Task A_batch_that_names_the_meal_carbs_keyed_apart_asks_the_source_nothing()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");

        using (ServedRecords.Open((_, _) => throw new InvalidOperationException("The batch holds the answer.")))
            await Decomposer().DecomposeBatchAsync(
                [InsulinAlone("meal-keyed"), Carbs("meal-keyed-carbs", "loop")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("meal-keyed-carbs");
    }

    [Fact]
    public async Task A_batch_whose_source_does_not_answer_for_meal_carbs_keyed_apart_writes_nothing()
    {
        var carbsId = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var edited = InsulinAlone("meal-keyed");
        edited.Insulin = 4;

        using (ServedRecords.Open((_, _) => throw new RecordUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: false)))
        {
            var write = () => Decomposer().DecomposeBatchAsync([Dose("other", "loop"), edited], WriteOrigin.Live);
            await write.Should().ThrowAsync<RecordUnansweredException>();
        }

        _context.ChangeTracker.Clear();
        var bolus = await _context.Boluses.AsNoTracking().SingleAsync();
        (bolus.LegacyId, bolus.Insulin).Should().Be(("meal-keyed", 3d));
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(carbsId);
    }

    [Fact]
    public async Task Meal_carbs_keyed_apart_go_with_the_meal_when_their_id_is_sent_with_an_unsupported_type()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");

        await Decomposer().DecomposeBatchAsync(
            [InsulinAlone("meal-keyed"), new Treatment { Id = "meal-keyed-carbs", EventType = "Unknown Event", Mills = At }],
            WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
    }

    /// <summary>Records the names of the methods called on what it wraps.</summary>
    private sealed class RecordsCalls : Castle.DynamicProxy.IInterceptor
    {
        public List<string> Names { get; } = [];

        public void Intercept(Castle.DynamicProxy.IInvocation invocation)
        {
            Names.Add(invocation.Method.Name);
            invocation.Proceed();
        }
    }

    /// <summary>
    /// The carbs of an echoed meal are read only for a batch that deletes carbs: beside the re-typed copy they are, and
    /// stay, and a pull of echoes alone reads the carbs under its own ids and no group's.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_carbs_of_an_echoed_meal_are_read_only_when_the_batch_deletes_carbs(bool retypesCopy, bool leftOut)
    {
        var mealCarbs = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.WrittenLive, true));
        await DecomposeAsync(Carbs("retyped", "aaps"));
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.WrittenLive, false));
        var copy = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "retyped").Select(c => c.Id).SingleAsync();
        await LinkAsync(RecordType.CarbIntake, primary: copy, mealCarbs);
        var calls = new RecordsCalls();
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit, stateSpans: _stateSpans.Object,
            carbIntakes: new ProxyGenerator().CreateInterfaceProxyWithTarget<ICarbIntakeRepository>(
                new CarbIntakeRepository(_factory, _dedup, _audit, NullLogger<CarbIntakeRepository>.Instance), calls));
        List<Treatment> batch = leftOut ? [] : [InsulinAlone("meal-keyed")];
        if (retypesCopy)
            batch.Add(RetypedNote("retyped"));
        else if (leftOut)
            batch.Add(RetypedNote("new-note"));

        using (NightscoutPull.Begin())
        using (LeftOutTreatments.Open(leftOut ? [InsulinAlone("meal-keyed")] : [], unchanged: [], unwritten: []))
            await decomposer.DecomposeBatchAsync(batch, WriteOrigin.Live);

        calls.Names.Count(n => n == nameof(ICarbIntakeRepository.GetGroupCarbsAsync)).Should().Be(retypesCopy ? 1 : 0);
        if (!retypesCopy)
            calls.Names.Count(n => n == nameof(ICarbIntakeRepository.GetByLegacyIdsAsync)).Should().BeLessThanOrEqualTo(1);
        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(retypesCopy ? ["meal-keyed-carbs"] : new[] { "meal-keyed-carbs", "retyped" });
    }

    /// <summary>
    /// A treatment left out of the batch keeps the records it still describes, and no more: one re-typed to what stores
    /// nothing of the dose, or invalidated, says nothing of it. One the source has not changed keeps the record whole,
    /// since an edit made in Nocturne may have made it what the treatment does not describe.
    /// </summary>
    [Theory]
    [InlineData(false, "Correction Bolus", null, true)]
    [InlineData(false, "Correction Bolus", false, false)]
    [InlineData(false, "Unknown Event", null, false)]
    [InlineData(true, "Unknown Event", null, true)]
    [InlineData(true, "Correction Bolus", false, false)]
    public async Task A_treatment_left_out_keeps_only_the_dose_it_still_describes(
        bool unchanged, string eventType, bool? isValid, bool stays)
    {
        await DecomposeAsync(Dose("retyped", "aaps"));
        await DecomposeAsync(Dose("other", "loop"));
        var other = await BolusIdAsync("other");
        await LinkAsync(RecordType.Bolus, primary: await BolusIdAsync("retyped"), other);
        var leftOut = Dose("other", "loop");
        (leftOut.EventType, leftOut.IsValid) = (eventType, isValid);
        if (eventType == "Unknown Event")
            leftOut.Insulin = null;

        using (LeftOutTreatments.Open(echoes: [], unchanged ? [leftOut] : [], unchanged ? [] : [leftOut]))
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().Select(b => b.Id).ToListAsync()).Should().Equal(stays ? new[] { other } : []);
    }

    /// <summary>
    /// Another source's carbs, stored apart from their bolus, are not written again, so their document may say they are
    /// gone while they are stored.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(25, true)]
    public async Task Meal_carbs_keyed_apart_stay_only_when_their_document_left_out_still_has_carbs(double served, bool stay)
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");

        using (LeftOutTreatments.Open(echoes: [], unchanged: [], [Carbs("meal-keyed-carbs", "import", grams: served)]))
            await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(stay ? 1 : 0);
    }

    /// <summary>What a pull left out is read from the tables the batch deletes from, once each, however much it is.</summary>
    [Fact]
    public async Task What_was_left_out_costs_one_read_of_each_table_the_batch_deletes_from()
    {
        await RetypeStatementsAsync("first", leftOut: 0);
        var none = await RetypeStatementsAsync("none", leftOut: 0);
        var one = await RetypeStatementsAsync("one", leftOut: 1);
        var many = await RetypeStatementsAsync("many", leftOut: 30);

        one.Should().Be(none + 1);
        many.Should().Be(one);
    }

    private async Task<int> RetypeStatementsAsync(string id, int leftOut)
    {
        await DecomposeAsync(Dose(id, "aaps"));
        _context.ChangeTracker.Clear();
        _statements.Clear();

        using (LeftOutTreatments.Open(echoes: [], unchanged: [], Enumerable.Range(0, leftOut).Select(i => Dose($"left-out-{i}", "loop"))))
            await Decomposer().DecomposeBatchAsync([RetypedNote(id)], WriteOrigin.Live);

        return _statements.All.Count;
    }

    /// <summary>
    /// Carbs with no legacy id were entered in Nocturne. A pull of their bolus without carbs takes them out only when
    /// write-back had sent them and the bolus was edited upstream since, whoever wrote them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pull_deletes_unkeyed_meal_carbs_only_when_the_source_was_sent_them(bool carbsSent)
    {
        await SeedSentMealAsync(carbsSent);

        await PullAsync(InsulinAlone("meal-keyed"));

        (await StoredCarbsAsync()).Should().HaveCount(carbsSent ? 0 : 1);
    }

    /// <summary>
    /// A meal of 40 g with no legacy id that write-back sent with its carbs, or with its bolus alone when not
    /// <paramref name="carbsSent"/>.
    /// </summary>
    private async Task SeedSentMealAsync(bool carbsSent = true)
    {
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        var sentMeal = InsulinAlone("meal-keyed");
        sentMeal.Carbs = 40;
        var sent = Accepted(sentMeal);
        await _context.Boluses.ExecuteUpdateAsync(b => b
            .SetProperty(x => x.WrittenLive, true).SetProperty(x => x.WriteBackSentFingerprint, sent));
        if (carbsSent)
            await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.WriteBackSentFingerprint, sent));
    }

    private static string? Accepted(Treatment sent) =>
        WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(sent)], DateTimeOffset.UtcNow);

    private async Task PullAsync(params Treatment[] documents)
    {
        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync(documents, WriteOrigin.Live);
    }

    /// <summary>An import deletes nothing, so it must not record the edit as applied.</summary>
    [Fact]
    public async Task Carbs_the_source_took_out_go_with_the_pull_after_an_import_that_left_them()
    {
        await SeedSentMealAsync();

        await ImportAsync(InsulinAlone("meal-keyed"));
        (await StoredCarbsAsync()).Should().ContainSingle();
        await PullAsync(InsulinAlone("meal-keyed"));

        (await StoredCarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Carbs_the_source_took_out_go_beside_another_bolus_of_the_group_that_did_not_change()
    {
        await SeedSentMealAsync();
        await AddCorrectionAsync();

        using (LeftOutTreatments.Open(echoes: [], unchanged: [Dose("correction", "loop")], []))
            await PullAsync(InsulinAlone("meal-keyed"));

        (await StoredCarbsAsync()).Should().BeEmpty();
    }

    /// <summary>The source holds the carbs as a record of their own, so its bolus never had them.</summary>
    [Fact]
    public async Task A_changed_bolus_of_the_source_leaves_the_carbs_a_person_added_to_it()
    {
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "", carbsSent: true);
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.DataSource, DataSources.NightscoutConnector));
        var sent = Accepted(Carbs("sent-carbs", "loop"));
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.WriteBackSentFingerprint, sent));
        var changed = InsulinAlone("meal-keyed");
        (changed.Insulin, changed.DataSource) = (3.5, DataSources.NightscoutConnector);

        await PullAsync(changed);

        (await _context.Boluses.AsNoTracking().SingleAsync()).Insulin.Should().Be(3.5);
        (await StoredCarbsAsync()).Should().ContainSingle().Which.Carbs.Should().Be(40);
    }

    /// <summary>Adds a bolus of 1.5 U, smaller than the meal's, to the group of the only carbs stored.</summary>
    private async Task AddCorrectionAsync()
    {
        var group = await _context.CarbIntakes.AsNoTracking().Select(c => c.CorrelationId).SingleAsync();
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "correction", DataSource = "loop",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Insulin = 1.5, CorrelationId = group,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Reads serve a group's carbs with its largest bolus, so the other is sent without carbs that no one took out. The
    /// doses stored before the batch say which one that was, whatever the batch makes of them.
    /// </summary>
    [Theory]
    [InlineData(null, 3.0, true)]
    [InlineData(null, 1.0, true)]
    [InlineData(1.5, 3.0, true)]
    [InlineData(1.5, null, false)]
    [InlineData(5.0, null, false)]
    public async Task Carbs_two_boluses_share_go_only_with_the_one_they_were_served_with(double? smaller, double? served, bool go)
    {
        SendWith(Grant);
        foreach (var carbsKey in new[] { "", "meal-keyed-carbs" })
        {
            await _context.Boluses.ExecuteDeleteAsync();
            await _context.CarbIntakes.ExecuteDeleteAsync();
            await SeedKeyedApartMealAsync("meal-keyed", carbsKey);
            await CarbsWrittenByAsync(Grant);
            await AddCorrectionAsync();
            List<Treatment> batch = [];
            if (smaller is { } correction)
                batch.Add(Dose("correction", "loop", correction));
            if (served is { } insulin)
            {
                var meal = InsulinAlone("meal-keyed");
                meal.Insulin = insulin;
                batch.Add(meal);
            }

            await Decomposer().DecomposeBatchAsync(batch, WriteOrigin.Live);

            _context.ChangeTracker.Clear();
            (await _context.CarbIntakes.CountAsync()).Should().Be(go ? 0 : 1, "the carbs are stored under \"{0}\"", carbsKey);
        }
    }

    /// <summary>A retry of a bolus must not delete the carbs a person entered beside it.</summary>
    [Theory]
    [InlineData("the sender", true, false)]
    [InlineData("another grant", true, true)]
    [InlineData("no grant", true, true)]
    [InlineData("no grant", false, true)]
    [InlineData("another grant", false, true)]
    public async Task Unkeyed_meal_carbs_go_only_when_the_credential_that_wrote_them_sends_the_meal_without(
        string writer, bool sentWithGrant, bool stay)
    {
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        await CarbsWrittenByAsync(writer switch
        {
            "the sender" => Grant,
            "another grant" => Guid.Parse("00000000-0000-0000-0000-0000000000cc"),
            _ => null,
        });
        if (sentWithGrant)
            SendWith(Grant);

        await DecomposeAsync(InsulinAlone("meal-keyed"));
        await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(stay ? 1 : 0);
    }

    /// <summary>
    /// The carbs were served apart while the bolus was gone, so the write reports them with it, and whoever follows the
    /// treatments can be told that they are part of it again.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(40.0)]
    [InlineData(55.0)]
    public async Task A_bolus_sent_again_after_it_was_taken_back_reports_the_carbs_that_stayed(double? carbs)
    {
        SendWith(Grant);
        var stayed = await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        await CarbsWrittenByAsync(Guid.Parse("00000000-0000-0000-0000-0000000000cc"));
        var invalid = InsulinAlone("meal-keyed");
        invalid.IsValid = false;
        await DecomposeAsync(invalid);
        _context.ChangeTracker.Clear();
        var again = InsulinAlone("meal-keyed");
        again.Carbs = carbs;

        var result = await Decomposer().DecomposeOneAsync(again, WriteOrigin.Live);

        result.UnchangedRecords.OfType<Nocturne.Core.Models.V4.CarbIntake>().Select(c => c.Id).Should().Equal(stayed);
    }

    private async Task SeedTakenBackMealAsync(string carbsKey, string? carbsSync = null)
    {
        SendWith(Grant);
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey, carbsSync);
        await CarbsWrittenByAsync(Guid.Parse("00000000-0000-0000-0000-0000000000cc"));
        var invalid = InsulinAlone("meal-keyed");
        invalid.IsValid = false;
        await DecomposeAsync(invalid);
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_bolus_sent_again_reports_no_held_food_log()
    {
        await SeedTakenBackMealAsync(carbsKey: "", FoodLogCarbs.Held(Guid.CreateVersion7()));

        var result = await Decomposer().DecomposeOneAsync(InsulinAlone("meal-keyed"), WriteOrigin.Live);

        result.UnchangedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task A_bolus_the_user_deleted_since_stores_and_reports_nothing_when_it_is_sent_again()
    {
        await SeedTakenBackMealAsync(carbsKey: "");
        await DecomposeAsync(InsulinAlone("meal-keyed"));
        await _context.Boluses.Where(b => b.LegacyId == "meal-keyed").ExecuteUpdateAsync(b => b
            .SetProperty(x => x.DeletedAt, DateTime.UtcNow)
            .SetProperty(x => EF.Property<bool>(x, NocturneDbContext.DeletedByUserProperty), true));
        _context.ChangeTracker.Clear();

        var result = await Decomposer().DecomposeOneAsync(InsulinAlone("meal-keyed"), WriteOrigin.Live);

        result.StoredRecords.Should().BeEmpty();
    }

    /// <summary>The batch leaves what its treatments would leave, sent one after the other.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Carbs_taken_back_in_the_batch_that_brings_their_bolus_back_are_counted_as_sent_in_turn(bool carbsFirst, int left)
    {
        await SeedTakenBackMealAsync("meal-keyed-carbs");
        var meal = InsulinAlone("meal-keyed");
        meal.Carbs = 40;
        var carbs = Carbs("meal-keyed-carbs", "loop");
        carbs.IsValid = false;

        await Decomposer().DecomposeBatchAsync(carbsFirst ? [carbs, meal] : [meal, carbs], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(left);
    }

    [Fact]
    public async Task Carbs_retyped_in_the_batch_that_brings_their_bolus_back_go()
    {
        await SeedTakenBackMealAsync("meal-keyed-carbs");

        await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed"), RetypedNote("meal-keyed-carbs")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(1);
    }

    /// <summary>The linker takes no two records further apart for one, in time or in grams.</summary>
    [Theory]
    [InlineData(20, 40, 1)]
    [InlineData(600, 40, 2)]
    [InlineData(20, 41, 1)]
    [InlineData(20, 42, 2)]
    public async Task Carbs_sent_with_a_bolus_that_comes_back_are_those_that_stayed_only_at_their_time_and_amount(
        int secondsApart, double grams, int count)
    {
        await SeedTakenBackMealAsync(carbsKey: "");
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.Timestamp, x => x.Timestamp.AddSeconds(-secondsApart)));
        var meal = InsulinAlone("meal-keyed");
        meal.Carbs = grams;

        await DecomposeAsync(meal);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(count);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Carbs_taken_back_beside_their_meal_are_counted_as_sent_in_turn(bool carbsFirst, int left)
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var meal = InsulinAlone("meal-keyed");
        meal.Carbs = 40;
        var carbs = Carbs("meal-keyed-carbs", "loop");
        carbs.IsValid = false;

        await Decomposer().DecomposeBatchAsync(carbsFirst ? [carbs, meal] : [meal, carbs], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(left);
        (await _context.Boluses.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task An_edit_that_leaves_out_unkeyed_carbs_beside_others_removes_the_served_ones(bool edit, int left)
    {
        SendWith(Grant);
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        await AddUnkeyedCarbsAsync(20);
        await CarbsWrittenByAsync(Grant);

        if (edit)
            await Decomposer().EditBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);
        else
            await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(left);
    }

    /// <summary>
    /// A signed-in person and a job name no grant, so what tells whose the carbs are is the writer of the bolus.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task A_bolus_taken_back_by_a_caller_with_no_grant_takes_the_carbs_of_its_writer(bool sameWriter, int left)
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.WriterGrantId, Grant));
        await CarbsWrittenByAsync(sameWriter ? Grant : Guid.Parse("00000000-0000-0000-0000-0000000000cc"));
        var invalid = InsulinAlone("meal-keyed");
        invalid.IsValid = false;

        await DecomposeAsync(invalid);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(left);
    }

    /// <summary>The re-type of a linked copy deletes every copy of it, but for the carbs that stay with their writer.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("meal-keyed-carbs")]
    public async Task Meal_carbs_of_another_writer_stay_beside_a_retyped_copy_of_them(string carbsKey)
    {
        SendWith(Grant);
        var stays = await SeedKeyedApartMealAsync("meal-keyed", carbsKey);
        await DecomposeAsync(Carbs("retyped", "aaps"));
        var copy = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "retyped").Select(c => c.Id).SingleAsync();
        await CarbsWrittenByAsync(Guid.Parse("00000000-0000-0000-0000-0000000000cc"));
        await LinkAsync(RecordType.CarbIntake, primary: copy, stays);

        await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed"), RetypedNote("retyped")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(stays);
    }

    /// <summary>The smaller bolus was served without the carbs, so sent without them it takes none out.</summary>
    [Fact]
    public async Task Meal_carbs_served_with_another_bolus_stay_beside_a_retyped_copy_of_them()
    {
        SendWith(Grant);
        var stays = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await AddCorrectionAsync();
        await DecomposeAsync(Carbs("retyped", "aaps"));
        var copy = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "retyped").Select(c => c.Id).SingleAsync();
        await CarbsWrittenByAsync(Grant);
        await LinkAsync(RecordType.CarbIntake, primary: copy, stays);

        await Decomposer().DecomposeBatchAsync([Dose("correction", "loop"), RetypedNote("retyped")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(stays);
    }

    /// <summary>Carbs that stay are not deleted for the record that is written onto their row by its sync key.</summary>
    [Fact]
    public async Task Meal_carbs_of_another_writer_stay_as_the_record_the_same_batch_writes_onto_their_row()
    {
        SendWith(Grant);
        var row = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs", carbsSync: "sync-1");
        await CarbsWrittenByAsync(Guid.Parse("00000000-0000-0000-0000-0000000000cc"));

        await Decomposer().DecomposeBatchAsync(
            [InsulinAlone("meal-keyed"), Carbs("new-carbs", "loop", "sync-1", grams: 45)], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var kept = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (kept.Id, kept.Carbs).Should().Be((row, 45.0));
    }

    [Fact]
    public async Task Unkeyed_meal_carbs_beside_others_of_the_group_stay_however_often_the_meal_is_sent_without_them()
    {
        SendWith(Grant);
        await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        await AddUnkeyedCarbsAsync(20);
        await CarbsWrittenByAsync(Grant);

        await DecomposeAsync(InsulinAlone("meal-keyed"));
        await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.Carbs).ToListAsync()).Should().BeEquivalentTo([40.0, 20.0]);
    }

    /// <summary>A copy is not served, so it does not take the place of the carbs once they are gone.</summary>
    [Fact]
    public async Task A_meal_sent_without_carbs_loses_the_served_ones_beside_a_copy_of_them()
    {
        SendWith(Grant);
        var served = await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "");
        var copy = await AddUnkeyedCarbsAsync(39.5);
        await _context.CarbIntakes.Where(c => c.Id == copy).ExecuteUpdateAsync(c => c.SetProperty(x => x.IsDuplicate, true));
        await CarbsWrittenByAsync(Grant);

        await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).ToListAsync()).Should().NotContain(served);
    }

    [Fact]
    public async Task A_meal_sent_without_carbs_loses_the_served_ones_beside_a_larger_held_food_log()
    {
        SendWith(Grant);
        var held = await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "", carbsSync: FoodLogCarbs.Held(Guid.CreateVersion7()));
        await AddUnkeyedCarbsAsync(30);
        await CarbsWrittenByAsync(Grant);

        await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(held);
    }

    /// <summary>The sync that comes after the split sends the carbs under the key the connector stored them under.</summary>
    [Fact]
    public async Task Meal_carbs_keyed_apart_that_a_persons_split_of_the_meal_replaces_are_not_stored_again_by_their_connector()
    {
        _context.AttributedTo(_audit);
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var splitCarbs = Carbs(PreBolusSplit.CarbsId("meal-keyed"), "loop");
        splitCarbs.PreBolusMealId = "meal-keyed";
        await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed"), splitCarbs], WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var connector = SystemAuditContext.ForService("connector:loop");
        _context.AttributedTo(connector);
        await TreatmentDecomposerDoubles.Stored(_factory, _dedup, connector, stateSpans: _stateSpans.Object)
            .DecomposeBatchAsync([Carbs("meal-keyed-carbs", "loop")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => new { c.LegacyId, c.Carbs }).ToListAsync())
            .Should().Equal(new { LegacyId = splitCarbs.Id, Carbs = 40.0 });
    }

    [Fact]
    public async Task An_unchanged_meal_that_loses_carbs_keyed_apart_is_reported_as_updated()
    {
        await DecomposeAsync(InsulinAlone("meal-keyed"));
        var again = await Decomposer().DecomposeOneAsync(InsulinAlone("meal-keyed"), WriteOrigin.Live);
        again.UpdatedRecords.Should().BeEmpty("the meal is sent as it is stored");
        var carbs = await AddUnkeyedCarbsAsync(40);
        await _context.CarbIntakes.Where(c => c.Id == carbs)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.LegacyId, "meal-keyed-carbs"));

        var result = await Decomposer().DecomposeOneAsync(InsulinAlone("meal-keyed"), WriteOrigin.Live);

        result.UpdatedRecords.OfType<Nocturne.Core.Models.V4.Bolus>().Should().ContainSingle().Which.LegacyId.Should().Be("meal-keyed");
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
    }

    /// <summary>The edit changed Nightscout's copy of the carbs, not what another source reported.</summary>
    [Fact]
    public async Task An_upstream_edit_that_takes_out_carbs_keyed_apart_promotes_another_sources_copy()
    {
        var mealCarbs = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var sentMeal = InsulinAlone("meal-keyed");
        sentMeal.Carbs = 40;
        var sent = WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(sentMeal)], DateTimeOffset.UtcNow);
        await _context.Boluses.ExecuteUpdateAsync(b => b
            .SetProperty(x => x.WrittenLive, true).SetProperty(x => x.WriteBackSentFingerprint, sent));
        await DecomposeAsync(Carbs("other-carbs", "xdrip"));
        var other = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "other-carbs").Select(c => c.Id).SingleAsync();
        await LinkAsync(RecordType.CarbIntake, primary: mealCarbs, other);
        await _context.CarbIntakes.Where(c => c.Id == other).ExecuteUpdateAsync(c => c.SetProperty(x => x.IsDuplicate, true));

        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var kept = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (kept.Id, kept.IsDuplicate).Should().Be((other, false));
    }

    /// <summary>No client is served a held food log, so a meal sent without its carbs does not take them out.</summary>
    [Fact]
    public async Task Control_held_food_log_carbs_in_a_meals_group_stay_when_the_meal_is_sent_without_carbs()
    {
        SendWith(Grant);
        var held = await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "", carbsSync: FoodLogCarbs.Held(Guid.CreateVersion7()));
        await CarbsWrittenByAsync(Grant);

        await DecomposeAsync(InsulinAlone("meal-keyed"));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(held);
    }

    [Fact]
    public async Task Control_unkeyed_meal_carbs_stay_as_the_record_the_same_batch_writes_onto_their_row()
    {
        SendWith(Grant);
        var row = await SeedKeyedApartMealAsync("meal-keyed", carbsKey: "", carbsSync: "sync-1");
        await CarbsWrittenByAsync(Grant);

        await Decomposer().DecomposeBatchAsync(
            [InsulinAlone("meal-keyed"), Carbs("new-carbs", "loop", "sync-1", grams: 45)], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        var kept = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        (kept.Id, kept.Carbs).Should().Be((row, 45.0));
    }

    [Fact]
    public async Task A_retyped_span_leaves_a_linked_span_the_same_batch_sends_again()
    {
        var retyped = SeedSpan("span-1");
        var other = SeedSpan("span-2", "other-source");
        await _context.SaveChangesAsync();
        await LinkAsync(RecordType.StateSpan, primary: retyped.Id, other.Id);

        await Decomposer().DecomposeBatchAsync(
        [
            Reclassified("span-1"),
            new Treatment { Id = "span-2", EventType = "Temporary Override", Mills = At, Duration = 30, DataSource = "other-source" },
        ], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.StateSpans.AsNoTracking().Select(s => s.Id).ToListAsync()).Should().Equal(other.Id);
    }

    [Fact]
    public async Task Dropped_meal_carbs_keyed_apart_leave_linked_carbs_the_same_batch_sends_again()
    {
        var mealCarbs = await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await DecomposeAsync(Carbs("other-carbs", "aaps"));
        var other = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "other-carbs").Select(c => c.Id).SingleAsync();
        await LinkAsync(RecordType.CarbIntake, primary: mealCarbs, other);

        await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed"), Carbs("other-carbs", "aaps")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(other);
    }

    [Fact]
    public async Task Meal_carbs_keyed_apart_and_retyped_in_the_same_batch_leave_the_record_they_became()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");

        await Decomposer().DecomposeBatchAsync(
            [InsulinAlone("meal-keyed"), Dose("meal-keyed-carbs", "loop")], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.Boluses.AsNoTracking().Select(b => b.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["meal-keyed", "meal-keyed-carbs"]);
    }

    [Fact]
    public async Task Carbs_that_hold_the_sync_key_of_dropped_meal_carbs_keyed_apart_are_stored_once()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs", carbsSync: "sync-1");

        await Decomposer().DecomposeBatchAsync(
            [InsulinAlone("meal-keyed"), Carbs("new-carbs", "loop", "sync-1", grams: 45)], WriteOrigin.Live);

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Carbs.Should().Be(45);
    }

    /// <summary>
    /// The new carbs hold the sync key of the carbs the batch re-types, so outside an import their own write deletes
    /// that row, apart from the drops after it. The import leaves the row, under the id of the carbs it now holds.
    /// </summary>
    [Fact]
    public async Task An_import_deletes_no_row_when_a_record_holds_the_sync_key_of_one_the_batch_retypes()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        SeedSpan("span-1");
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45), Reclassified("span-1"));

        _context.ChangeTracker.Clear();
        (await DeletedRowsAsync()).Should().Be(0);
        (await _context.Notes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("retyped", "the re-type was applied");
        (await _context.Boluses.AsNoTracking().SingleAsync()).LegacyId.Should().Be("span-1");
        (await _context.StateSpans.CountAsync()).Should().Be(1);
        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
    }

    private Task<TreatmentDecomposition> ImportAsync(params Treatment[] treatments) => ImportAsync(Decomposer(), treatments);

    private static async Task<TreatmentDecomposition> ImportAsync(TreatmentDecomposer decomposer, params Treatment[] treatments)
    {
        using (NightscoutImport.Begin())
            return await decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Backfill);
    }

    private async Task<List<(string? LegacyId, double Carbs)>> StoredCarbsAsync()
    {
        _context.ChangeTracker.Clear();
        return [.. (await _context.CarbIntakes.AsNoTracking().OrderBy(c => c.LegacyId).ToListAsync()).Select(c => (c.LegacyId, c.Carbs))];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pull_of_the_retyped_treatment_alone_leaves_the_record_an_import_wrote_onto_its_row(bool retypedFirst)
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        Treatment[] batch = [RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45)];
        await ImportAsync(retypedFirst ? batch : [.. Enumerable.Reverse(batch)]);

        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
        (await _context.Notes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("retyped");
    }

    /// <summary>
    /// The pages of one import, each stored by a decomposer of its own with what the pages before it noted, in the
    /// form a checkpoint keeps it.
    /// </summary>
    private async Task ImportPagesAsync(params Treatment[][] pages)
    {
        var stored = "[]";
        foreach (var page in pages)
        {
            var rows = new ImportedRows(JsonSerializer.Deserialize<List<ImportedRow>>(stored));
            using (NightscoutImport.Begin(rows))
                await Decomposer().DecomposeBatchAsync(page, WriteOrigin.Backfill);
            stored = JsonSerializer.Serialize(rows.Notes);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_pull_of_the_retyped_treatment_alone_leaves_the_record_another_page_of_the_import_wrote_onto_its_row(
        bool retypedFirst, bool pageBetween)
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        var row = await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).SingleAsync();
        Treatment[] retyped = [RetypedNote("retyped")];
        Treatment[] other = [Carbs("new-carbs", "aaps", "sync-1", grams: 45)];
        Treatment[][] between = pageBetween ? [[Carbs("unrelated", "aaps", "sync-2", grams: 5)]] : [];
        await ImportPagesAsync(retypedFirst ? [retyped, .. between, other] : [other, .. between, retyped]);

        (await DeletedRowsAsync()).Should().Be(0);
        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        (await StoredCarbsAsync()).Should().Contain(("new-carbs", 45)).And.NotContain(c => c.LegacyId == "retyped");
        (await _context.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == "new-carbs")).Id.Should().Be(row);
        var note = await _context.Notes.AsNoTracking().SingleAsync();
        note.LegacyId.Should().Be("retyped");
        (await _context.CarbIntakes.AsNoTracking().AnyAsync(c => c.CorrelationId == note.CorrelationId))
            .Should().BeFalse("the two are different records");
    }

    [Fact]
    public async Task Two_imports_share_nothing_they_noted()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));

        await ImportAsync(Carbs("new-carbs", "aaps", "sync-1", grams: 45));
        await ImportAsync(RetypedNote("retyped"));

        (await StoredCarbsAsync()).Should().Equal(("retyped", 45));
    }

    [Fact]
    public async Task An_import_keeps_the_row_of_a_treatment_it_reads_with_its_part_again()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));

        await ImportPagesAsync(
            [RetypedNote("retyped")],
            [Carbs("retyped", "aaps", "sync-1", grams: 40)],
            [Carbs("new-carbs", "aaps", "sync-1", grams: 45)]);

        (await StoredCarbsAsync()).Should().Equal(("retyped", 45));
    }

    [Fact]
    public async Task An_import_keeps_the_row_a_retyped_treatment_wrote_again_after_another_record_did()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));

        await ImportPagesAsync(
            [Carbs("new-carbs", "aaps", "sync-1", grams: 45)],
            [Carbs("retyped", "aaps", "sync-1", grams: 40)],
            [RetypedNote("retyped")]);

        (await StoredCarbsAsync()).Should().Equal(("retyped", 40));
    }

    /// <summary>The two halves of a meal share a group, and each writes its own row.</summary>
    [Fact]
    public async Task An_import_does_not_hand_the_bolus_of_a_retyped_meal_to_the_treatment_of_its_carbs()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");

        await ImportPagesAsync(
            [InsulinAlone("meal-keyed"), Carbs("meal-keyed-carbs", "loop")],
            [RetypedNote("meal-keyed")]);

        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().SingleAsync()).LegacyId.Should().Be("meal-keyed");
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("meal-keyed-carbs");
    }

    /// <summary>The re-typed treatment's note must not take the sync key of its row, which the other record's note holds.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_with_a_note_keeps_both_when_another_page_of_the_import_retypes_the_treatment_of_its_row(
        bool retypedFirst)
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        var withNote = Carbs("new-carbs", "aaps", "sync-1", grams: 45);
        withNote.Notes = "lunch";
        Treatment[] retyped = [RetypedNote("retyped")];
        Treatment[] other = [withNote];

        await ImportPagesAsync(retypedFirst ? [retyped, other] : [other, retyped]);

        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
        if (!retypedFirst)
        {
            (await _context.Notes.AsNoTracking().Select(n => n.LegacyId + ":" + n.Text).ToListAsync())
                .Should().BeEquivalentTo(["retyped:re-typed", "new-carbs:lunch"]);
        }
    }

    /// <summary>The last record written onto the row is the one it holds.</summary>
    [Fact]
    public async Task A_row_two_pages_wrote_with_other_records_goes_to_the_later_one()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));

        await ImportPagesAsync(
            [Carbs("first", "aaps", "sync-1", grams: 45)],
            [Carbs("second", "aaps", "sync-1", grams: 50)],
            [RetypedNote("retyped")]);

        (await StoredCarbsAsync()).Should().Equal(("second", 50));
    }

    [Fact]
    public async Task A_second_import_of_a_retyped_treatment_and_the_record_on_its_row_gives_the_same_rows()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45));
        var row = await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).SingleAsync();
        var note = await _context.Notes.AsNoTracking().Select(n => n.Id).SingleAsync();

        await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45));

        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(row);
        (await _context.Notes.AsNoTracking().SingleAsync()).Id.Should().Be(note);
        (await DeletedRowsAsync()).Should().Be(0);
    }

    /// <summary>The carbs of "retyped", which write-back sent.</summary>
    private async Task SeedSentCarbsAsync()
    {
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "retyped", DataSource = "aaps", SyncIdentifier = "sync-1",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Carbs = 40, CorrelationId = Guid.CreateVersion7(),
            WrittenLive = true, WriteBackSentFingerprint = "sent-as-retyped",
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<(string? LegacyId, double Carbs, bool WrittenLive, string? Sent)> OnlyCarbsAsync()
    {
        _context.ChangeTracker.Clear();
        var row = await _context.CarbIntakes.AsNoTracking().SingleAsync();
        return (row.LegacyId, row.Carbs, row.WrittenLive, row.WriteBackSentFingerprint);
    }

    /// <summary>What write-back sent of the re-typed treatment names documents the row no longer holds.</summary>
    [Fact]
    public async Task A_row_an_import_hands_to_another_record_keeps_nothing_of_the_sends_of_the_retyped_one()
    {
        await SeedSentCarbsAsync();

        await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45));

        (await OnlyCarbsAsync()).Should().Be(("new-carbs", 45d, false, (string?)null));
    }

    /// <summary>
    /// The re-typed treatment's note takes the sync key of its stored carbs, which the other record's note holds too,
    /// so the batch stores the other's alone.
    /// </summary>
    [Fact]
    public async Task An_import_leaves_the_row_under_the_retyped_id_when_the_other_records_note_takes_the_place_of_its_note()
    {
        await SeedSentCarbsAsync();
        var other = Carbs("new-carbs", "aaps", "sync-1", grams: 45);
        other.Notes = "lunch";

        var result = await ImportAsync(RetypedNote("retyped"), other);

        result.Rejected.Should().BeEmpty();
        (await OnlyCarbsAsync()).Should().Be(("retyped", 45d, true, "sent-as-retyped"));
        (await _context.Notes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("new-carbs");
    }

    [Fact]
    public async Task An_import_leaves_the_row_under_the_retyped_id_when_the_user_deleted_its_note()
    {
        await SeedSentCarbsAsync();
        var deleted = new NoteEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "retyped", DataSource = "aaps", Text = "re-typed",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, DeletedAt = DateTime.UtcNow,
        };
        _context.Notes.Add(deleted);
        _context.Entry(deleted).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45));

        result.Rejected.Should().BeEmpty();
        (await OnlyCarbsAsync()).Should().Be(("retyped", 45d, true, "sent-as-retyped"));
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// The carbs are under an id of their own, and join the group of the record written onto them, so a later pull of
    /// the meal does not find them.
    /// </summary>
    [Fact]
    public async Task An_import_leaves_meal_carbs_keyed_apart_under_their_own_id_when_a_record_takes_their_row()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs", carbsSync: "sync-1", carbsSent: true);

        await ImportAsync(InsulinAlone("meal-keyed"), Carbs("new-carbs", "loop", "sync-1", grams: 45));

        (await OnlyCarbsAsync()).Should().Be(("meal-keyed-carbs", 45d, true, (string?)null));

        using (NightscoutPull.Begin())
            await Decomposer().DecomposeBatchAsync([InsulinAlone("meal-keyed")], WriteOrigin.Live);

        (await StoredCarbsAsync()).Should().Equal(("meal-keyed-carbs", 45));
    }

    /// <summary>Under the re-typed id the row would go with the next pull of the note.</summary>
    [Fact]
    public async Task An_import_hands_the_row_of_carbs_it_retypes_to_the_meal_written_onto_it()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        var meal = InsulinAlone("meal-keyed");
        meal.Carbs = 45;

        await ImportAsync(RetypedNote("meal-keyed-carbs"), meal);
        (await StoredCarbsAsync()).Should().Equal(("meal-keyed", 45));
        await PullAsync(RetypedNote("meal-keyed-carbs"));

        (await StoredCarbsAsync()).Should().Equal(("meal-keyed", 45));
    }

    [Fact]
    public async Task An_import_stores_the_carbs_of_a_meal_once_when_another_page_wrote_a_record_onto_its_bolus()
    {
        await SeedKeyedApartMealAsync("meal-keyed", "meal-keyed-carbs");
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.SyncIdentifier, "sync-1"));
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.DataSource, "aaps"));
        var other = Dose("new-bolus", "loop", insulin: 3);
        var meal = InsulinAlone("meal-keyed");
        (other.SyncIdentifier, meal.SyncIdentifier, meal.Carbs) = ("sync-1", "sync-1", 40);

        await ImportPagesAsync([other], [meal]);

        (await StoredCarbsAsync()).Should().Equal(("meal-keyed-carbs", 40));
    }

    [Fact]
    public async Task An_import_of_two_records_with_one_sync_key_and_no_retype_leaves_the_row_under_the_first_id()
    {
        await ImportAsync(Carbs("first", "aaps", "sync-1"));

        await ImportAsync(Carbs("second", "aaps", "sync-1", grams: 45));

        (await StoredCarbsAsync()).Should().Equal(("first", 45));
    }

    private static Treatment CarbsWithNote(string id, string notes, double grams)
    {
        var carbs = Carbs(id, DataSources.NightscoutConnector, "sync-1", grams);
        carbs.Notes = notes;
        return carbs;
    }

    private static Treatment KeyedNote(string id)
    {
        var note = RetypedNote(id);
        (note.DataSource, note.SyncIdentifier) = (DataSources.NightscoutConnector, "sync-1");
        return note;
    }

    private async Task<TreatmentDecomposition> ReadAsync(bool import, params Treatment[] treatments)
    {
        if (import)
            return await ImportAsync(treatments);
        using (NightscoutPull.Begin())
            return await Decomposer().DecomposeBatchAsync(treatments, WriteOrigin.Live);
    }

    private async Task<List<(string? LegacyId, string? Text)>> StoredNotesAsync()
    {
        _context.ChangeTracker.Clear();
        return [.. (await _context.Notes.AsNoTracking().OrderBy(n => n.LegacyId).ToListAsync()).Select(n => (n.LegacyId, (string?)n.Text))];
    }

    private static IEnumerable<string?> HeldByAnother(TreatmentDecomposition result) =>
        result.HeldByAnother.Cast<Nocturne.Core.Models.V4.IV4Record>().Select(r => r.LegacyId);

    /// <summary>
    /// The re-typed treatment's note takes the sync key of its stored carbs, which the other record's note holds. A
    /// second write of the batch finds only the stored one by its id, and must not write the other onto its row.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Of_two_notes_with_one_sync_key_one_is_stored_the_other_is_reported_and_a_second_write_changes_neither(
        bool import, bool retypedFirst)
    {
        await ReadAsync(import, Carbs("retyped", DataSources.NightscoutConnector, "sync-1"));
        Treatment[] Batch()
        {
            Treatment[] batch = [KeyedNote("retyped"), CarbsWithNote("other", "lunch", grams: 45)];
            return retypedFirst ? batch : [.. Enumerable.Reverse(batch)];
        }

        var (stored, left) = retypedFirst ? (("other", "lunch"), "retyped") : (("retyped", "re-typed"), "other");
        for (var write = 0; write < 3; write++)
        {
            var result = await ReadAsync(import, Batch());

            (await StoredNotesAsync()).Should().Equal(stored);
            HeldByAnother(result).Should().Equal(left);
            (await StoredCarbsAsync()).Should().ContainSingle().Which.Carbs.Should().Be(45);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_copies_of_one_dose_in_a_batch_one_is_stored_and_the_other_is_reported(bool import)
    {
        var result = await ReadAsync(
            import,
            Carbs("first", DataSources.NightscoutConnector, "sync-1", grams: 30),
            Carbs("second", DataSources.NightscoutConnector, "sync-1", grams: 45));

        HeldByAnother(result).Should().Equal("first");
        (await StoredCarbsAsync()).Should().Equal(("second", 45));
    }

    [Fact]
    public async Task A_dose_uploaded_again_under_a_new_id_still_takes_the_row_of_the_old_one_the_batch_holds_too()
    {
        await ReadAsync(import: false, Carbs("old", DataSources.NightscoutConnector, "sync-1", grams: 30));

        await ReadAsync(
            import: false,
            Carbs("old", DataSources.NightscoutConnector, "sync-1", grams: 30),
            Carbs("corrected", DataSources.NightscoutConnector, "sync-1", grams: 45));

        (await StoredCarbsAsync()).Should().Equal(("old", 45));
    }

    /// <summary>The <c>_id</c> a Nightscout gives a document it stores <paramref name="seconds"/> after the dose.</summary>
    private static string StoredAfter(int seconds) => $"{At / 1000 + seconds:x8}aabbccddee000001";

    private static readonly string Older = StoredAfter(10);
    private static readonly string Newer = StoredAfter(20);

    private static Treatment Version(string id, double grams) => Carbs(id, DataSources.NightscoutConnector, "sync-1", grams);

    /// <summary>The documents of one dose, 30 g and then 45 g, however the reads split and order them.</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task Of_two_documents_of_one_dose_the_newest_counts_whichever_is_read_last(
        bool import, bool newerFirst, bool apart)
    {
        Treatment[] Documents() => newerFirst ? [Version(Newer, 45), Version(Older, 30)] : [Version(Older, 30), Version(Newer, 45)];

        for (var sync = 0; sync < 2; sync++)
        {
            Treatment[][] calls = apart ? [.. Documents().Select(d => new[] { d })] : [Documents()];
            foreach (var call in calls)
                await ReadAsync(import, call);
            (await StoredCarbsAsync()).Should().Equal((Newer, 45));
        }
    }

    /// <summary>The span of a pump suspension is found by the id its event was stored under.</summary>
    [Fact]
    public async Task A_device_event_keeps_the_id_it_was_stored_under_when_a_newer_document_of_it_is_read()
    {
        static Treatment SiteChange(string id) => new()
        {
            Id = id, EventType = "Site Change", Mills = At, DataSource = DataSources.NightscoutConnector, SyncIdentifier = "sync-1",
        };
        await ReadAsync(import: false, SiteChange(Older));

        await ReadAsync(import: false, SiteChange(Newer));

        _context.ChangeTracker.Clear();
        (await _context.DeviceEvents.AsNoTracking().SingleAsync()).LegacyId.Should().Be(Older);
    }

    /// <summary>The unknown one says nothing of the order of the other two, so it does not come between them.</summary>
    [Fact]
    public async Task A_document_of_unknown_age_between_two_others_does_not_let_the_older_one_count()
    {
        await ReadAsync(import: false, Version(Newer, 45), Version(MongoObjectId.NewObjectId(), 99), Version(Older, 30));

        (await StoredCarbsAsync()).Should().Equal((Newer, 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_document_read_alone_leaves_the_dose_and_is_reported(bool import)
    {
        await ReadAsync(import, Version(Newer, 45));

        var result = await ReadAsync(import, Version(Older, 30));

        HeldByAnother(result).Should().Equal(Older);
        result.StoredRecords.Should().BeEmpty();
        (await StoredCarbsAsync()).Should().Equal((Newer, 45));
    }

    [Fact]
    public async Task The_dose_keeps_its_row_when_a_newer_document_counts()
    {
        await ReadAsync(import: false, Version(Older, 30));
        var row = await _context.CarbIntakes.AsNoTracking().Select(c => c.Id).SingleAsync();

        var result = await ReadAsync(import: false, Version(Older, 30), Version(Newer, 45));

        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Id.Should().Be(row);
        result.UpdatedRecords.OfType<Nocturne.Core.Models.V4.CarbIntake>().Should().OnlyContain(c => c.LegacyId == Newer && c.Carbs == 45);
        (await DeletedRowsAsync()).Should().Be(0);
    }

    /// <summary>An upload says itself what counts: the client that sends it last corrected the dose.</summary>
    [Fact]
    public async Task An_upload_under_an_older_id_is_still_written_onto_the_dose()
    {
        await DecomposeAsync(Carbs(Newer, "loop", "sync-1", grams: 45));

        await DecomposeAsync(Carbs(Older, "loop", "sync-1", grams: 30));

        (await StoredCarbsAsync()).Should().Equal((Newer, 30));
    }

    /// <summary>The ids Nocturne makes have the shape of an ObjectId and say nothing of when a document was stored.</summary>
    [Fact]
    public async Task Documents_whose_ids_do_not_say_when_they_were_stored_are_taken_in_the_order_they_are_read()
    {
        var made = MongoObjectId.NewObjectId();
        await ReadAsync(import: false, Version(Newer, 45));

        await ReadAsync(import: false, Version(made, 30));

        (await StoredCarbsAsync()).Should().Equal((Newer, 30));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task The_newest_document_counts_for_the_carbs_of_a_meal_whose_other_document_holds_carbs_alone(
        bool import, bool mealNewer, bool mealLast)
    {
        var (mealId, carbsId) = mealNewer ? (Newer, Older) : (Older, Newer);
        Treatment Meal()
        {
            var meal = Dose(mealId, DataSources.NightscoutConnector, insulin: 3);
            (meal.EventType, meal.Carbs, meal.SyncIdentifier) = ("Meal Bolus", 30, "sync-1");
            return meal;
        }

        Treatment[] order = mealLast ? [Version(carbsId, 45), Meal()] : [Meal(), Version(carbsId, 45)];
        await ReadAsync(import, order[0]);
        foreach (var document in (Treatment[])[order[1], Meal(), Version(carbsId, 45), Meal()])
        {
            await ReadAsync(import, document);

            (await StoredCarbsAsync()).Should().Equal((Newer, mealNewer ? 30 : 45));
            (await _context.Boluses.AsNoTracking().Select(b => new { b.LegacyId, b.Insulin }).ToListAsync())
                .Should().Equal(new { LegacyId = (string?)mealId, Insulin = 3.0 });
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task An_older_document_takes_the_dose_of_a_newer_one_that_was_retyped(bool import, bool retypedFirst)
    {
        await ReadAsync(import, Version(Newer, 45));
        var retyped = RetypedNote(Newer);
        retyped.DataSource = DataSources.NightscoutConnector;

        await ReadAsync(import, retypedFirst ? [retyped, Version(Older, 30)] : [Version(Older, 30), retyped]);

        (await StoredCarbsAsync()).Should().Equal((Older, 30));
        (await StoredNotesAsync()).Select(n => n.LegacyId).Should().Equal(Newer);
    }

    /// <summary>The echo of a send is known by the id the dose was sent under.</summary>
    [Fact]
    public async Task A_dose_write_back_sent_keeps_its_id_when_a_newer_document_counts()
    {
        await ReadAsync(import: false, Version(Older, 30));
        await _context.CarbIntakes.ExecuteUpdateAsync(c => c.SetProperty(x => x.WriteBackSentFingerprint, "sent"));

        await ReadAsync(import: false, Version(Newer, 45));

        (await StoredCarbsAsync()).Should().Equal((Older, 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_keeps_its_id_when_another_row_holds_the_newer_one(bool deletedByUser)
    {
        await ReadAsync(import: false, Version(Older, 30));
        var holder = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = Newer, DataSource = "aaps", Carbs = 45,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            DeletedAt = deletedByUser ? DateTime.UtcNow : null,
        };
        _context.CarbIntakes.Add(holder);
        _context.Entry(holder).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = deletedByUser;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        using (NightscoutPull.Begin())
            await new CarbIntakeRepository(_factory, _dedup, _audit, NullLogger<CarbIntakeRepository>.Instance).BulkCreateAsync(
            [
                new Nocturne.Core.Models.V4.CarbIntake
                {
                    LegacyId = Newer, DataSource = DataSources.NightscoutConnector, SyncIdentifier = "sync-1", Carbs = 45,
                    Timestamp = holder.Timestamp,
                },
            ], WriteOrigin.Live);

        (await StoredCarbsAsync()).Should().Contain((Older, 45));
    }

    /// <summary>A resend that names its record by the sync key alone is a version of it, not another record.</summary>
    [Fact]
    public async Task A_version_with_no_id_of_its_own_still_updates_the_row_another_of_the_batch_is_stored_under()
    {
        var repository = new NoteRepository(_factory, _dedup, _audit, NullLogger<NoteRepository>.Instance);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        Nocturne.Core.Models.V4.Note Version(string? id, string text) => new()
        {
            LegacyId = id, DataSource = "loop", SyncIdentifier = "sync-1", Timestamp = at, Text = text,
        };
        await repository.BulkUpsertAsync([Version("first", "old")], WriteOrigin.Live);

        var written = await repository.BulkUpsertAsync([Version("first", "old"), Version(null, "new")], WriteOrigin.Live);

        written.HeldByAnother.Should().BeEmpty();
        (await StoredNotesAsync()).Should().Equal(("first", "new"));
    }

    /// <summary>
    /// A recent pull leaves the stored note out and sends the other alone, on every sync, since no row is stored under
    /// its id.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_note_sent_alone_does_not_overwrite_the_note_of_a_treatment_the_pull_left_out(bool echo)
    {
        var second = CarbsWithNote("second", "lunch", grams: 45);
        await ReadAsync(import: false, second);

        TreatmentDecomposition result;
        using (LeftOutTreatments.Open(echoes: echo ? [second] : [], unchanged: echo ? [] : [second], unwritten: []))
            result = await ReadAsync(import: false, KeyedNote("first"));

        (await StoredNotesAsync()).Should().Equal(("second", "lunch"));
        HeldByAnother(result).Should().Equal("first");
    }

    /// <summary>Write-back sends a meal as one document under its bolus's id, or its carbs apart under an id made of it.</summary>
    [Fact]
    public async Task A_copy_that_is_the_carbs_of_a_meal_is_asked_for_under_the_ids_the_meal_was_sent_under_too()
    {
        var carbs = await SeedKeyedApartMealAsync("meal", "meal-carbs", carbsSent: true);
        await DecomposeAsync(Carbs("retyped", "aaps"));
        var retyped = await _context.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == "retyped").Select(c => c.Id).SingleAsync();
        await LinkAsync(RecordType.CarbIntake, retyped, carbs);

        var (scope, asked) = Source(_ => true);
        using (scope)
            await Decomposer().DecomposeBatchAsync([RetypedNote("retyped")], WriteOrigin.Live);

        asked.Should().ContainSingle().Which.OtherIds.Should().Equal("meal", PreBolusSplit.WriteBackCarbsId("meal"));
        (await StoredCarbsAsync()).Should().Equal(("meal-carbs", 40));
    }

    [Fact]
    public async Task An_import_leaves_the_row_under_the_retyped_id_when_the_user_deleted_a_record_of_the_new_id()
    {
        await ImportAsync(Carbs("retyped", "aaps", "sync-1"));
        var deleted = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "new-carbs", DataSource = "aaps",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Carbs = 45, DeletedAt = DateTime.UtcNow,
        };
        _context.CarbIntakes.Add(deleted);
        _context.Entry(deleted).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await ImportAsync(RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45));

        (await StoredCarbsAsync()).Should().ContainSingle().Which.LegacyId.Should().Be("retyped");
    }

    /// <summary>
    /// The refused re-type stored no row of its own, so the carb row is the only one that says write-back sent the
    /// treatment.
    /// </summary>
    [Fact]
    public async Task An_import_leaves_the_row_under_the_retyped_id_when_the_retype_is_refused()
    {
        await ImportAsync(Carbs("retyped", "loop", "sync-1"));

        var result = await ImportAsync(
            RefusingTempBasals(), RetypedTempBasal("retyped"), Carbs("new-carbs", "loop", "sync-1", grams: 45));

        result.Rejected.Keys.Should().Equal(0);
        (await StoredCarbsAsync()).Should().Equal(("retyped", 45));

        await ImportAsync(RetypedTempBasal("retyped"), Carbs("new-carbs", "loop", "sync-1", grams: 45));

        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
    }

    [Fact]
    public async Task A_pull_of_a_retyped_treatment_and_a_record_with_its_sync_key_stores_the_record_under_its_own_id()
    {
        using (NightscoutPull.Begin())
        {
            await Decomposer().DecomposeBatchAsync([Carbs("retyped", "aaps", "sync-1")], WriteOrigin.Live);
            await Decomposer().DecomposeBatchAsync(
                [RetypedNote("retyped"), Carbs("new-carbs", "aaps", "sync-1", grams: 45)], WriteOrigin.Live);
        }

        (await StoredCarbsAsync()).Should().Equal(("new-carbs", 45));
        (await _context.Notes.AsNoTracking().SingleAsync()).LegacyId.Should().Be("retyped");
    }

    private static Treatment Reclassified(string id) =>
        new() { Id = id, EventType = "Correction Bolus", Mills = At, Insulin = 1 };

    [Fact]
    public async Task The_removed_note_does_not_hold_off_a_later_upload_that_writes_it_again()
    {
        await DecomposeAsync(PlainNote());
        await DecomposeAsync(EffectiveSwitch());

        (await _context.GetBlockingLegacyIdsAsync<NoteEntity>(["aaps-1"])).Held.Should().BeEmpty(
            "a reclassification is not the user deleting the note");
    }

    [Fact]
    public async Task A_profile_switch_reuploaded_as_a_note_loses_its_activation()
    {
        await DecomposeAsync(new Treatment
        {
            Id = "ps-1", EventType = "Profile Switch", Mills = At, Profile = "Weekend", Duration = 0,
            ProfileJson = """{"units":"mmol","dia":5,"basal":[{"time":"00:00","timeAsSeconds":0,"value":0.9}]}""",
        });

        await DecomposeAsync(new Treatment { Id = "ps-1", EventType = "Note", Mills = At, Notes = "Weekend" });

        (await _context.ProfileActivations.CountAsync()).Should().Be(0);
        (await _context.ProfileActivations.IgnoreQueryFilters().SingleAsync())
            .Should().Match<ProfileActivationEntity>(a => a.LegacyId == "ps-1" && a.DeletedAt != null);
        (await _context.GetBlockingLegacyIdsAsync<ProfileActivationEntity>(["ps-1"])).Held.Should().BeEmpty(
            "a reclassification is not the user deleting the switch");
        (await _context.Notes.SingleAsync()).Text.Should().Be("Weekend");
    }

    [Fact]
    public async Task A_bolus_wizard_edited_to_drop_its_carbs_loses_only_the_carb_half()
    {
        await DecomposeAsync(BolusWizard(carbs: 40));
        (await _context.CarbIntakes.CountAsync()).Should().Be(1);

        await DecomposeAsync(BolusWizard(carbs: null));

        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.Boluses.SingleAsync()).Insulin.Should().Be(4);
        (await _context.BolusCalculations.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_reupload_of_the_same_kind_removes_nothing()
    {
        await DecomposeAsync(BolusWizard(carbs: 40, notes: "lunch"));
        await DecomposeAsync(BolusWizard(carbs: 40, notes: "lunch"));

        (await DeletedRowsAsync()).Should().Be(0);
        (await _context.Boluses.CountAsync()).Should().Be(1);
        (await _context.CarbIntakes.CountAsync()).Should().Be(1);
        (await _context.BolusCalculations.CountAsync()).Should().Be(1);
        (await _context.Notes.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_reupload_of_an_effective_profile_switch_removes_nothing()
    {
        await DecomposeAsync(EffectiveSwitch());
        await DecomposeAsync(EffectiveSwitch());

        (await DeletedRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_meal_resent_as_one_half_drops_the_stored_twin()
    {
        // A meal stored before meals were decomposed by content: a 0 U bolus beside the carbs
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "meal-pre-fix",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Insulin = 0,
            CorrelationId = Guid.CreateVersion7(),
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "meal-pre-fix",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Carbs = 60,
            CorrelationId = Guid.CreateVersion7(),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await Decomposer().DecomposeOneAsync(
            new Treatment { Id = "meal-pre-fix", EventType = "Meal Bolus", Mills = At, Carbs = 60 }, WriteOrigin.Live);

        result.UpdatedRecords.OfType<Nocturne.Core.Models.V4.CarbIntake>().Should().ContainSingle().Which.Carbs.Should().Be(60);
        result.CreatedRecords.Should().BeEmpty();
        _context.ChangeTracker.Clear();
        _context.Boluses.IgnoreQueryFilters().AsNoTracking().Where(b => b.LegacyId == "meal-pre-fix")
            .Should().ContainSingle().Which.DeletedAt.Should().NotBeNull("the zero-unit twin is no longer part of the record");
    }

    [Fact]
    public async Task A_meal_resent_as_insulin_alone_drops_the_carbs_a_connector_keyed_apart()
    {
        var correlation = Guid.CreateVersion7();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "meal-keyed",
            Timestamp = at,
            Insulin = 3,
            CorrelationId = correlation,
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "meal-keyed-carbs",
            Timestamp = at,
            Carbs = 40,
            CorrelationId = correlation,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await DecomposeAsync(new Treatment { Id = "meal-keyed", EventType = "Meal Bolus", Mills = At, Insulin = 3 });

        _context.CarbIntakes.IgnoreQueryFilters().AsNoTracking().Where(c => c.LegacyId == "meal-keyed-carbs")
            .Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        _context.Boluses.AsNoTracking().Count(b => b.LegacyId == "meal-keyed").Should().Be(1);
    }

    [Fact]
    public async Task A_pulled_copy_of_the_carbs_write_back_split_off_a_meal_names_the_meal()
    {
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "meal-split",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Carbs = 40,
            CorrelationId = Guid.CreateVersion7(),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var pulled = new Treatment
        {
            Id = MongoObjectId.Coerce(PreBolusSplit.WriteBackCarbsId("meal-split")),
            EventType = "Carb Correction",
            Mills = At,
            Carbs = 40,
            DataSource = DataSources.NightscoutConnector,
        };

        using (NightscoutPull.Begin())
            await Decomposer().ResolveStoredIdentitiesAsync([pulled]);

        pulled.Id.Should().Be("meal-split");

        var uploaded = new Treatment
        {
            Id = MongoObjectId.Coerce(PreBolusSplit.WriteBackCarbsId("meal-split")),
            EventType = "Carb Correction",
            Mills = At,
            Carbs = 40,
            DataSource = DataSources.NightscoutConnector,
        };
        await Decomposer().ResolveStoredIdentitiesAsync([uploaded]);
        uploaded.Id.Should().NotBe("meal-split", "an upload that claims the connector as its source is no pull");
    }

    [Fact]
    public async Task A_meal_under_a_temp_basals_id_leaves_the_temp_basal()
    {
        _context.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "syn-temp-basal",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Rate = 1.25, Origin = "Algorithm",
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await DecomposeAsync(
            new Treatment { Id = "syn-temp-basal", EventType = "Meal Bolus", Mills = At, Insulin = 0.0014756944 });

        (await _context.TempBasals.CountAsync()).Should().Be(1);
    }

    private async Task SeedTempBasalAsync(string id = "syn-temp-basal")
    {
        _context.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = id,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Rate = 1.25,
            Origin = "Algorithm",
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static Treatment NoteUnderTempBasal(string id = "syn-temp-basal") =>
        new() { Id = id, EventType = "Note", Mills = At, Notes = "n" };

    private static Treatment BolusUnderTempBasal(string id = "syn-temp-basal") =>
        new() { Id = id, EventType = "Correction Bolus", Mills = At, Insulin = 1 };

    [Fact]
    public async Task A_bolus_after_a_note_under_a_temp_basals_id_replaces_the_temp_basal_as_when_sent_one_at_a_time()
    {
        await SeedTempBasalAsync();

        await Decomposer().DecomposeBatchAsync([NoteUnderTempBasal(), BolusUnderTempBasal()], WriteOrigin.Live);

        (await _context.Boluses.CountAsync()).Should().Be(1);
        (await _context.TempBasals.CountAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_note_then_a_bolus_under_a_temp_basals_id_leave_the_same_rows_in_one_batch_as_in_two()
    {
        await SeedTempBasalAsync("sent-separately");
        await SeedTempBasalAsync("sent-together");
        await DecomposeAsync(NoteUnderTempBasal("sent-separately"));
        await DecomposeAsync(BolusUnderTempBasal("sent-separately"));

        await Decomposer().DecomposeBatchAsync(
            [NoteUnderTempBasal("sent-together"), BolusUnderTempBasal("sent-together")], WriteOrigin.Live);

        async Task<(int Boluses, int TempBasals, int Notes)> RowsOf(string id) => (
            await _context.Boluses.CountAsync(e => e.LegacyId == id),
            await _context.TempBasals.CountAsync(e => e.LegacyId == id),
            await _context.Notes.CountAsync(e => e.LegacyId == id));
        (await RowsOf("sent-together")).Should().Be(await RowsOf("sent-separately"));
        (await RowsOf("sent-together")).Should().Be((1, 0, 0));
    }

    [Fact]
    public async Task A_bolus_alone_under_a_temp_basals_id_is_refused_and_the_temp_basal_stays()
    {
        await SeedTempBasalAsync();

        await DecomposeAsync(BolusUnderTempBasal());

        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.TempBasals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Carbs_alone_under_a_temp_basals_id_are_refused_and_the_temp_basal_stays()
    {
        await SeedTempBasalAsync();

        await DecomposeAsync(new Treatment { Id = "syn-temp-basal", EventType = "Carb Correction", Mills = At, Carbs = 15 });

        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.TempBasals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_bolus_then_a_note_under_a_temp_basals_id_leave_the_note_alone()
    {
        await SeedTempBasalAsync();

        await Decomposer().DecomposeBatchAsync([BolusUnderTempBasal(), NoteUnderTempBasal()], WriteOrigin.Live);

        (await _context.Boluses.CountAsync()).Should().Be(0);
        (await _context.TempBasals.CountAsync()).Should().Be(0);
        (await _context.Notes.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Carbs_with_no_event_type_and_no_id_are_stored()
    {
        await DecomposeAsync(new Treatment { Mills = At, Carbs = 20 });

        (await _context.CarbIntakes.SingleAsync()).Carbs.Should().Be(20);
    }
}
