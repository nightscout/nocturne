using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// The seed writes its newest day before the rest of its history, then the older days oldest first, once each.
/// </summary>
public class SampleDataSeederNewestFirstTests : IDisposable
{
    private const int Days = 14;
    private readonly SampleDataSeederHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static readonly TenantContext Tenant = new(SampleDataSeederHarness.TenantId, "test", "Test", true, false);

    private Task<SampleDataSeedResult> SeedAsync() => _harness.CreateSeeder().SeedAsync(Tenant, Days, ownerSubjectId: null);

    [Fact]
    public async Task The_first_chunk_is_the_newest_day()
    {
        await SeedAsync();

        var chunks = _harness.History.Chunks;
        var newest = chunks[0].Entries.Select(e => e.Mills).ToList();
        var allNewest = chunks.SelectMany(c => c.Entries).Max(e => e.Mills);
        newest.Max().Should().Be(allNewest, "the newest reading is written first");
        (newest.Max() - newest.Min()).Should().BeLessThan(
            (long)SampleDataSeeder.NewestFirst.TotalMilliseconds, "only the newest day is written first");
        chunks.Skip(1).SelectMany(c => c.Entries).Should().OnlyContain(
            e => e.Mills < newest.Min(), "every later chunk is older than the newest day");
    }

    [Fact]
    public async Task Every_generated_record_is_written_once_and_counted()
    {
        var result = await SeedAsync();

        var chunks = _harness.History.Chunks;
        chunks.Sum(c => c.Entries.Count).Should().Be(result.Entries, "no step falls between the newest day and the rest");
        chunks.Sum(c => c.Treatments.Count).Should().Be(result.Treatments);
        chunks.Sum(c => c.Statuses.Count).Should().Be(result.DeviceStatuses);
        _harness.History.HeartRates.Should().HaveCount(result.HeartRates);
        _harness.History.Steps.Should().HaveCount(result.StepCounts);
        result.Treatments.Should().BePositive();
        result.DeviceStatuses.Should().BePositive();
        result.HeartRates.Should().BePositive();
        result.StepCounts.Should().BePositive();
    }

    [Fact]
    public async Task The_older_days_follow_oldest_first_each_reading_written_once()
    {
        await SeedAsync();

        var older = _harness.History.Chunks.Skip(1).ToList();
        older.Should().HaveCountGreaterThan(1, "fourteen days of readings fill more than one chunk");
        older.Zip(older.Skip(1)).Should().OnlyContain(
            pair => pair.First.Entries.Max(e => e.Mills) < pair.Second.Entries.Min(e => e.Mills),
            "each older chunk follows the one before it");

        var ids = _harness.History.Chunks.SelectMany(c => c.Entries).Select(e => e.Id).ToList();
        ids.Should().OnlyHaveUniqueItems();
        _harness.History.Chunks.SelectMany(c => c.Statuses).Select(s => s.Id).Should().OnlyHaveUniqueItems();
        _harness.History.Completions.Should().Be(1, "the pump modes are folded once, after the last chunk");
    }

    [Fact]
    public async Task A_seed_cancelled_while_it_writes_the_older_days_writes_no_further_chunk()
    {
        using var cancel = new CancellationTokenSource();
        var seeder = _harness.CreateSeeder();
        _harness.History.BeforeChunk = async (index, _) =>
        {
            if (index != 1)
                return;
            // Long enough for the generation to have the next chunk waiting, which the seed must not write either.
            await Task.Delay(TimeSpan.FromSeconds(1));
            await cancel.CancelAsync();
        };

        var seeding = () => seeder.SeedAsync(Tenant, Days, ownerSubjectId: null, ct: cancel.Token);

        await seeding.Should().ThrowAsync<OperationCanceledException>();
        _harness.History.Chunks.Should().HaveCount(2, "the older chunk being written when the seed was cancelled is the last");
    }

    [Fact]
    public async Task The_alarm_history_follows_the_generated_glucose()
    {
        var result = await SeedAsync();

        result.AlertExcursions.Should().BePositive("two weeks of the generated glucose cross the alarm thresholds");
    }

    [Fact]
    public async Task The_newest_days_meals_list_their_foods_before_the_older_history_and_every_meal_after_it()
    {
        int? linkedBeforeOlderHistory = null;
        var seeder = _harness.CreateSeeder();
        _harness.History.BeforeChunk = async (index, ct) =>
        {
            if (index != 1)
                return;
            await using var db = _harness.Db.CreateContext();
            linkedBeforeOlderHistory = await db.TreatmentFoods.CountAsync(ct);
        };

        await seeder.SeedAsync(Tenant, Days, ownerSubjectId: null);

        linkedBeforeOlderHistory.Should().BePositive("the newest day's meals list their foods before the older history");
        var newestDay = _harness.History.Chunks[0].Entries.Min(e => e.Mills).ToUtcDateTime();
        await using var read = _harness.Db.CreateContext();
        var linkedMeals = await read.TreatmentFoods.Select(f => f.CarbIntake!.Timestamp).ToListAsync();
        linkedMeals.Should().Contain(at => at < newestDay, "an older meal lists its foods once its intake is stored");
    }
}
