using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Connectors;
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

    [Theory]
    [InlineData(ConnectorFoodEntryStatus.Pending, true)]
    [InlineData(ConnectorFoodEntryStatus.Matched, false)]
    public async Task AReCorrection_ReportsAPendingEntryItMovedAsCorrectedAndNeverAsOneToMatch(
        ConnectorFoodEntryStatus status, bool reported)
    {
        await _repository.UpsertAsync([Import(Stored, "Dinner"), Import(Stored, "Dinner", id: "unmoved")]);
        await SetStatusAsync("entry-1", status);
        var id = (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.ExternalEntryId == "entry-1")).Id;
        ConnectorFoodEntryImport[] imports = [Import(Corrected, "Dinner"), Import(Stored, "Dinner", id: "unmoved")];
        foreach (var import in imports)
            import.IsRecorrection = true;

        var upsert = await _repository.UpsertAsync(imports);

        upsert.EntriesToMatch.Should().BeEmpty();
        upsert.Recorrected.Should().Equal(reported ? [id] : []);
        (await _context.ConnectorFoodEntries.AsNoTracking().SingleAsync(e => e.Id == id)).ConsumedAt.Should().Be(Corrected);
    }

    [Fact]
    public async Task AStoredNameOnANewEntry_IsNotWrittenAsItsName()
    {
        await _repository.UpsertAsync([Import(Corrected, name: null, storedName: "Dinner")]);

        (await RowAsync()).MealName.Should().BeEmpty();
    }

    [Fact]
    public async Task StoredEntries_AreTheNameAndTimeOfEveryEntryOfTheSourceThatIsNotDeleted()
    {
        await _repository.UpsertAsync(
        [
            Import(Stored, "Dinner", id: "pending"),
            Import(Corrected, "Lunch", id: "matched"),
            Import(Stored, "Snack", id: "dismissed"),
            Import(Stored, null, id: "unnamed"),
            Import(Stored, "Lunch", id: "deleted"),
            Import(Stored, "Snack", id: "pending", source: "cronometer-connector"),
        ]);
        await SetStatusAsync("matched", ConnectorFoodEntryStatus.Matched);
        await SetStatusAsync("dismissed", ConnectorFoodEntryStatus.Standalone);
        await SetStatusAsync("deleted", ConnectorFoodEntryStatus.Deleted);

        var entries = await _repository.GetStoredEntriesAsync(Source);

        entries.Should().BeEquivalentTo(new Dictionary<string, StoredFoodEntry>
        {
            ["pending"] = new("Dinner", Stored),
            ["matched"] = new("Lunch", Corrected),
            ["dismissed"] = new("Snack", Stored),
            ["unnamed"] = new("", Stored),
        });
    }

    private Task SetStatusAsync(string id, ConnectorFoodEntryStatus status) =>
        _context.ConnectorFoodEntries.Where(e => e.ExternalEntryId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, status));
}
