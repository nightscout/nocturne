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

    private Task<SampleDataSeedResult> SeedAsync() => _harness.CreateSeeder().SeedAsync(
        new TenantContext(SampleDataSeederHarness.TenantId, "test", "Test", true, false), Days, ownerSubjectId: null);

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
        result.Treatments.Should().BePositive();
        result.DeviceStatuses.Should().BePositive();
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
}
