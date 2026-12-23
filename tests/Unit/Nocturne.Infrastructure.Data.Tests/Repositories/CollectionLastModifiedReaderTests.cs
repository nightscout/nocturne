using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>When a profile read last changed: the newest write or the newest delete since erased, which a share cannot read.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class CollectionLastModifiedReaderTests : IDisposable
{
    private static readonly DateTime Written = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.NewGuid(), "test");
    private readonly NocturneDbContext _context;
    private readonly CategoryReadContext _reader = new();

    public CollectionLastModifiedReaderTests()
    {
        _context = _db.CreateContext();
        _context.Clock = new FakeTimeProvider(Written);
        _context.ReadingFrom(reader: _reader);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private Task<ProfileChange> ReadAsync() => new CollectionLastModifiedReader(_context.AsFactory()).ProfileChangeAsync(default);

    private async Task WriteAsync()
    {
        _context.TherapySettings.Add(new TherapySettingsEntity { Id = Guid.CreateVersion7(), Timestamp = Written, ProfileName = "Day" });
        await _context.SaveChangesAsync();
    }

    private async Task EraseAsync(string table, DateTime deletedAt)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = _context.TenantId,
            RecordTable = table,
            KeyKind = RecreationBlockKind.Id,
            Key = Guid.NewGuid().ToString(),
            DeletedAt = deletedAt,
        });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task Nothing_written_has_no_time() => (await ReadAsync()).Should().Be(new ProfileChange(null));

    [Theory]
    [InlineData("therapy_settings")]
    [InlineData("basal_schedules")]
    [InlineData("carb_ratio_schedules")]
    [InlineData("sensitivity_schedules")]
    [InlineData("target_range_schedules")]
    public async Task A_delete_since_erased_counts_when_it_is_the_newest_change(string table)
    {
        await EraseAsync(table, Written.AddMinutes(-5));
        (await ReadAsync()).Should().Be(new ProfileChange(Written.AddMinutes(-5)), "no row is left");

        await WriteAsync();
        (await ReadAsync()).Should().Be(new ProfileChange(Written));

        await EraseAsync(table, Written.AddMinutes(5));
        (await ReadAsync()).Should().Be(new ProfileChange(Written.AddMinutes(5)));
    }

    [Fact]
    public async Task An_erased_record_of_another_collection_does_not_count()
    {
        await WriteAsync();
        await EraseAsync("boluses", Written.AddMinutes(5));

        (await ReadAsync()).Should().Be(new ProfileChange(Written));
    }

    [Fact]
    public async Task A_share_is_told_it_cannot_read_it()
    {
        await WriteAsync();
        _reader.MarkShare();

        (await ReadAsync()).Should().Be(new ProfileChange(null, Unreadable: true));
    }
}
