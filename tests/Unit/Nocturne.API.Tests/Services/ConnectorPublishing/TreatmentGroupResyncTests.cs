using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The records that share one correlation id are one meal. A source that sends its bolus again, with the group's id,
/// with another or with none, takes nothing from the meal and adds nothing that is not of it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TreatmentGroupResyncTests : IDisposable
{
    private const string Source = DataSources.TConnectSyncConnector;

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Stored = Guid.CreateVersion7();
    private static readonly Guid Sent = Guid.CreateVersion7();

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static Bolus Dose(Guid? group, bool keyed = true) => new()
    {
        Timestamp = Noon,
        Insulin = 4,
        LegacyId = "bolus-1",
        SyncIdentifier = keyed ? "bolus-1" : null,
        DataSource = Source,
        CorrelationId = group,
    };

    private static CarbIntake SourceCarbs(Guid? group, bool keyed = true) => new()
    {
        Timestamp = Noon,
        Carbs = 40,
        LegacyId = "carbs-1",
        SyncIdentifier = keyed ? "carbs-1" : null,
        DataSource = Source,
        CorrelationId = group,
    };

    /// <summary>Carbs that a person entered.</summary>
    private async Task AddAsync(double carbs, Guid? group)
    {
        _store.Context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Noon.AddMinutes(1),
            Carbs = carbs,
            CorrelationId = group,
        });
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task SyncAsync(Bolus? bolus, params CarbIntake[] carbs)
    {
        if (bolus is not null)
            (await _store.Publisher.PublishBolusesAsync([bolus], Source, WriteOrigin.Live)).Should().BeTrue();
        _store.Context.ChangeTracker.Clear();
        if (carbs.Length > 0)
            (await _store.Publisher.PublishCarbIntakesAsync(carbs, Source, WriteOrigin.Live)).Should().BeTrue();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task<Guid?> BolusGroupAsync() =>
        (await _store.Context.Boluses.AsNoTracking().SingleAsync()).CorrelationId;

    /// <summary>The amounts of the carbs that share the bolus's id.</summary>
    private async Task<double[]> CarbsOfTheMealAsync()
    {
        var group = await BolusGroupAsync();
        group.Should().NotBeNull();
        return await _store.Context.CarbIntakes.AsNoTracking()
            .Where(c => c.CorrelationId == group).Select(c => c.Carbs).OrderBy(c => c).ToArrayAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_a_person_added_stay_with_a_bolus_sent_again_under_another_id(bool keyed)
    {
        await SyncAsync(Dose(Stored, keyed));
        await AddAsync(25, Stored);
        await AddAsync(10, Guid.CreateVersion7());
        await AddAsync(11, null);
        _store.Changes.Clear();

        await SyncAsync(Dose(Sent, keyed));

        (await BolusGroupAsync()).Should().Be(Sent);
        (await CarbsOfTheMealAsync()).Should().Equal(25);
        _store.Changes.Changes.Select(change => change.RecordType).Should().Contain(typeof(CarbIntake), "a cache of carbs holds the meal under its old id");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_a_person_added_stay_with_a_bolus_sent_again_with_no_id(bool keyed)
    {
        await SyncAsync(Dose(Stored, keyed));
        await AddAsync(25, Stored);

        await SyncAsync(Dose(null, keyed));

        (await BolusGroupAsync()).Should().Be(Stored);
        (await CarbsOfTheMealAsync()).Should().Equal(25);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_pair_sent_together_is_one_meal_with_what_a_person_added_when_only_the_bolus_was_stored(
        bool keyed, bool grouped)
    {
        await SyncAsync(Dose(grouped ? Stored : null, keyed));
        if (grouped)
            await AddAsync(25, Stored);

        await SyncAsync(Dose(Sent, keyed), SourceCarbs(Sent, keyed));

        (await CarbsOfTheMealAsync()).Should().Equal(grouped ? [25, 40] : [40]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pair_sent_together_is_one_meal_with_what_a_person_added_when_only_the_carbs_were_stored(bool keyed)
    {
        await SyncAsync(null, SourceCarbs(Stored, keyed));
        await AddAsync(25, Stored);

        await SyncAsync(Dose(Sent, keyed), SourceCarbs(Sent, keyed));

        (await CarbsOfTheMealAsync()).Should().Equal(25, 40);
    }

    [Fact]
    public async Task Two_records_the_source_now_sends_apart_are_apart_and_what_a_person_added_stays_with_the_bolus()
    {
        await SyncAsync(Dose(Stored), SourceCarbs(Stored));
        await AddAsync(25, Stored);

        await SyncAsync(Dose(Sent), SourceCarbs(Guid.CreateVersion7()));

        (await CarbsOfTheMealAsync()).Should().Equal(25);
        (await _store.Context.CarbIntakes.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_bolus_another_source_stored_under_the_same_legacy_id_keeps_its_group()
    {
        await SyncAsync(Dose(Stored, keyed: false));
        await _store.Context.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.DataSource, "another"));

        await SyncAsync(Dose(Sent, keyed: false));

        (await BolusGroupAsync()).Should().Be(Stored);
    }

    [Fact]
    public async Task A_single_create_by_its_sync_key_moves_the_meal_whole_or_leaves_it()
    {
        var boluses = new BolusRepository(
            new TestNocturneDbContextFactory(_store.Context), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
            NullLogger<BolusRepository>.Instance, _store.Changes);
        await SyncAsync(Dose(Stored));
        await AddAsync(25, Stored);

        await boluses.UpsertAsync(Dose(null), WriteOrigin.Live);
        _store.Context.ChangeTracker.Clear();
        (await BolusGroupAsync()).Should().Be(Stored);
        (await CarbsOfTheMealAsync()).Should().Equal(25);

        _store.Changes.Clear();
        await boluses.UpsertAsync(Dose(Sent), WriteOrigin.Live);
        _store.Context.ChangeTracker.Clear();
        (await BolusGroupAsync()).Should().Be(Sent);
        (await CarbsOfTheMealAsync()).Should().Equal(25);
        _store.Changes.Changes.Select(change => change.RecordType).Should().Contain(typeof(CarbIntake));
    }

    [Fact]
    public async Task A_bolus_sent_again_unchanged_writes_no_member_of_its_group()
    {
        await SyncAsync(Dose(Stored));
        await AddAsync(25, Stored);
        var before = (await _store.Context.CarbIntakes.AsNoTracking().SingleAsync()).SysUpdatedAt;

        await SyncAsync(Dose(Stored));

        (await _store.Context.CarbIntakes.AsNoTracking().SingleAsync()).SysUpdatedAt.Should().Be(before);
    }

    [Fact]
    public async Task Only_the_records_whose_key_a_live_row_of_a_group_holds_are_of_a_stored_group()
    {
        var boluses = new BolusRepository(
            new TestNocturneDbContextFactory(_store.Context), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
            NullLogger<BolusRepository>.Instance);
        await SyncAsync(Dose(Stored));
        var single = Dose(null);
        single.LegacyId = single.SyncIdentifier = "bolus-3";
        await SyncAsync(single);
        var held = Dose(null);
        var otherSource = Dose(null);
        otherSource.DataSource = "another";
        var otherKey = Dose(null);
        otherKey.SyncIdentifier = "bolus-2";

        (await boluses.OfStoredGroupsAsync([held, single, otherSource, otherKey, Dose(null, keyed: false)]))
            .Should().ContainSingle().Which.Should().BeSameAs(held);
    }
}
