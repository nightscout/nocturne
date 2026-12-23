using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Carbs of a meal, published under the legacy id of the bolus over the row that an earlier sync stored under the id of
/// the entry.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MealCarbsPublishTests : IDisposable
{
    private const string Source = DataSources.MyLifeConnector;

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Group = Guid.CreateVersion7();

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static CarbIntake Carbs(string id, double carbs, string source = Source) => new()
    {
        LegacyId = id,
        Timestamp = id.StartsWith("bolus", StringComparison.Ordinal) ? Noon.AddMinutes(1) : Noon,
        Carbs = carbs,
        DataSource = source,
        CorrelationId = id.StartsWith("bolus", StringComparison.Ordinal) ? Group : null,
    };

    private async Task StoredAsync(params CarbIntake[] rows)
    {
        foreach (var bySource in rows.GroupBy(row => row.DataSource!))
            (await _store.Publisher.PublishCarbIntakesAsync(bySource, bySource.Key, WriteOrigin.Live)).Should().BeTrue();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task SyncAsync(CarbIntake record, params string[] others)
    {
        (await _store.Publisher.PublishMealCarbsAsync(
            [record], new Dictionary<string, IReadOnlyList<string>> { [record.LegacyId!] = others }, Source, WriteOrigin.Live))
            .Should().BeTrue();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task EditAsync(string id, Action<CarbIntakeEntity> edit, params string[] fields)
    {
        var row = await _store.Context.CarbIntakes.SingleAsync(c => c.LegacyId == id);
        edit(row);
        row.EditedFields = fields;
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private Task DeleteAsPersonAsync(string id) =>
        _store.Context.CarbIntakes.Where(row => row.LegacyId == id)
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.DeletedAt, Noon.AddDays(1))
                .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), true));

    private async Task<List<(string? Id, double Carbs)>> LiveAsync() =>
        [.. (await _store.Context.CarbIntakes.AsNoTracking().OrderBy(c => c.LegacyId).ToListAsync()).Select(c => (c.LegacyId, c.Carbs))];

    [Fact]
    public async Task The_row_of_the_entry_becomes_the_row_of_the_bolus()
    {
        await StoredAsync(Carbs("entry", 30));
        var before = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync();

        await SyncAsync(Carbs("bolus", 30), "entry");

        var row = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync();
        row.Id.Should().Be(before.Id, "the foods a person linked to it name the row");
        (row.LegacyId, row.Carbs, row.Timestamp, row.CorrelationId).Should().Be(("bolus", 30, Noon.AddMinutes(1), Group));
    }

    [Fact]
    public async Task What_a_person_changed_on_the_row_stays_when_it_moves()
    {
        await StoredAsync(Carbs("entry", 30));
        await EditAsync("entry", row => row.Carbs = 45, nameof(CarbIntake.Carbs));

        await SyncAsync(Carbs("bolus", 30), "entry");
        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Should().Equal(("bolus", 45));
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("bolus")]
    public async Task Carbs_that_a_person_deleted_do_not_come_back_under_the_other_id(string id)
    {
        await StoredAsync(Carbs(id, 30));
        await DeleteAsPersonAsync(id);

        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_entry_stays_when_a_person_deleted_the_carbs_of_the_bolus()
    {
        await StoredAsync(Carbs("entry", 30), Carbs("bolus", 30));
        await DeleteAsPersonAsync("bolus");

        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Should().Equal(("entry", 30));
    }

    [Fact]
    public async Task Carbs_stored_under_both_ids_stay_once()
    {
        await StoredAsync(Carbs("entry", 30), Carbs("bolus", 30), Carbs("other", 12));

        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Should().Equal(("bolus", 30), ("other", 12));
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("bolus")]
    public async Task Carbs_stored_under_both_ids_stay_as_the_person_who_changed_one_left_them(string edited)
    {
        await StoredAsync(Carbs("entry", 30), Carbs("bolus", 30));
        await EditAsync(edited, row => row.Carbs = 0, nameof(CarbIntake.Carbs));

        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Sum(row => row.Carbs).Should().Be(30);
    }

    [Fact]
    public async Task The_carbs_of_a_bolus_stand_for_every_entry_beside_it()
    {
        await StoredAsync(Carbs("entry-1", 30), Carbs("entry-2", 10));

        await SyncAsync(Carbs("bolus", 40), "entry-1", "entry-2");

        (await LiveAsync()).Should().Equal(("bolus", 40));
    }

    [Fact]
    public async Task Entries_of_which_a_person_changed_one_stay_apart()
    {
        await StoredAsync(Carbs("entry-1", 30), Carbs("entry-2", 10));
        await EditAsync("entry-2", row => row.Carbs = 15, nameof(CarbIntake.Carbs));

        await SyncAsync(Carbs("bolus", 40), "entry-1", "entry-2");

        (await LiveAsync()).Should().Equal(("entry-1", 30), ("entry-2", 15));
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 45)]
    public async Task A_bolus_that_has_another_entry_now_takes_its_amount_unless_a_person_set_one(bool edited, double expected)
    {
        await StoredAsync(Carbs("bolus", 30));
        if (edited)
            await EditAsync("bolus", row => row.Carbs = 45, nameof(CarbIntake.Carbs));

        await SyncAsync(Carbs("bolus", 20), "entry");

        (await LiveAsync()).Should().Equal(("bolus", expected));
    }

    [Fact]
    public async Task A_row_of_another_source_does_not_move()
    {
        await StoredAsync(Carbs("entry", 30, DataSources.GlookoConnector));

        await SyncAsync(Carbs("bolus", 30), "entry");

        (await LiveAsync()).Should().Equal(("bolus", 30), ("entry", 30));
    }

    [Fact]
    public async Task Deleting_the_carbs_of_a_bolus_leaves_the_bolus_and_what_other_sources_stored()
    {
        await StoredAsync(Carbs("bolus", 30), Carbs("bolus-2", 12, DataSources.GlookoConnector));
        (await _store.Publisher.PublishBolusesAsync(
            [new Bolus { LegacyId = "bolus", Timestamp = Noon, Insulin = 4, DataSource = Source }], Source, WriteOrigin.Live)).Should().BeTrue();

        (await _store.Publisher.DeleteCarbIntakesAsync(Source, new HashSet<string> { "bolus", "bolus-2" })).Should().Be(1);

        (await LiveAsync()).Should().Equal(("bolus-2", 12));
        (await _store.Context.Boluses.CountAsync()).Should().Be(1);

        await SyncAsync(Carbs("bolus", 30), "entry");
        (await LiveAsync()).Should().HaveCount(2, "the source can send them again");
    }
}
