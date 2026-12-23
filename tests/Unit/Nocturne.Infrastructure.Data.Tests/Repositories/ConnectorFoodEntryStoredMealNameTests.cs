using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// An inferred time read from an entry's stored meal name moves the entry while it still holds that name,
/// and the name is never written as one the source sent.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectorFoodEntryStoredMealNameTests : IDisposable
{
    private const string Source = "myfitnesspal-connector";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Stored = new(2026, 7, 10, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Corrected = new(2026, 7, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly ConnectorFoodEntryRepository _repository;

    public ConnectorFoodEntryStoredMealNameTests()
    {
        _context = _db.CreateContext();
        _repository = new ConnectorFoodEntryRepository(
            _context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private static ConnectorFoodEntryImport Import(
        DateTimeOffset at, string? name, string? storedName = null, string id = "entry-1", string source = Source) => new()
        {
            ConnectorSource = source,
            ExternalEntryId = id,
            ConsumedAt = at,
            MealName = name,
            StoredMealName = storedName,
            IsTimeInferred = true,
        };

    private Task<ConnectorFoodEntryEntity> RowAsync() => _context.ConnectorFoodEntries.AsNoTracking().SingleAsync();

    [Fact]
    public async Task ATimeReadFromTheStoredName_MovesTheEntryAndKeepsItsName()
    {
        await _repository.UpsertAsync([Import(Stored, "Dinner")]);
        var id = (await RowAsync()).Id;

        await _repository.UpsertAsync([Import(Corrected, name: null, storedName: "Dinner")]);

        var row = await RowAsync();
        (row.Id, row.ConsumedAt, row.MealName).Should().Be((id, Corrected, "Dinner"));
    }

    [Theory]
    [InlineData("Lunch")]
    [InlineData(null)]
    public async Task ATimeReadFromAnotherName_LeavesTheEntryWhereItIs(string? readFrom)
    {
        await _repository.UpsertAsync([Import(Stored, "Dinner")]);

        await _repository.UpsertAsync([Import(Corrected, name: null, storedName: readFrom)]);

        var row = await RowAsync();
        (row.ConsumedAt, row.MealName).Should().Be((Stored, "Dinner"));
    }

    [Fact]
    public async Task AStoredNameOnANewEntry_IsNotWrittenAsItsName()
    {
        await _repository.UpsertAsync([Import(Corrected, name: null, storedName: "Dinner")]);

        (await RowAsync()).MealName.Should().BeEmpty();
    }

    [Fact]
    public async Task StoredMealNames_AreThoseOfEveryEntryOfTheSourceThatIsNotDeleted()
    {
        await _repository.UpsertAsync(
        [
            Import(Stored, "Dinner", id: "pending"),
            Import(Stored, "Lunch", id: "matched"),
            Import(Stored, "Snack", id: "dismissed"),
            Import(Stored, null, id: "unnamed"),
            Import(Stored, "Lunch", id: "deleted"),
            Import(Stored, "Snack", id: "pending", source: "cronometer-connector"),
        ]);
        await SetStatusAsync("matched", ConnectorFoodEntryStatus.Matched);
        await SetStatusAsync("dismissed", ConnectorFoodEntryStatus.Standalone);
        await SetStatusAsync("deleted", ConnectorFoodEntryStatus.Deleted);

        var names = await _repository.GetStoredMealNamesAsync(Source);

        names.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["pending"] = "Dinner",
            ["matched"] = "Lunch",
            ["dismissed"] = "Snack",
            ["unnamed"] = "",
        });
    }

    private Task SetStatusAsync(string id, ConnectorFoodEntryStatus status) =>
        _context.ConnectorFoodEntries.Where(e => e.ExternalEntryId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, status));
}
