using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>What <see cref="CarbIntakeRepository.GetDeletedByPersonAsync"/> answers for an hour of Tidepool.</summary>
[Trait("Category", "Unit")]
public sealed class CarbIntakeDeletedByPersonTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Noon = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly CarbIntakeRepository _repository;

    public CarbIntakeDeletedByPersonTests()
    {
        _context = _db.CreateContext();
        _context.TenantId = TenantId;
        _repository = new CarbIntakeRepository(
            new TestNocturneDbContextFactory(_context), Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
            NullLogger<CarbIntakeRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private async Task<CarbIntakeEntity> AddAsync(
        string id, int minute = 0, double carbs = 45, string source = DataSources.TidepoolConnector, bool deleted = true, bool byPerson = true,
        string[]? edited = null, int storedHour = 0, int deletedHour = 2)
    {
        var row = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = id,
            DataSource = source,
            Timestamp = Noon.AddMinutes(minute),
            Carbs = carbs,
            EditedFields = edited,
            DeletedAt = deleted ? Noon.AddHours(deletedHour) : null,
        };
        _context.CarbIntakes.Add(row);
        if (deleted)
            _context.Entry(row).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = byPerson;
        await _context.SaveChangesAsync();
        await _context.CarbIntakes.IgnoreQueryFilters().Where(e => e.Id == row.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.SysCreatedAt, Noon.AddHours(storedHour)));
        return row;
    }

    private async Task LogEditAsync(CarbIntakeEntity row, object replaced)
    {
        _context.MutationAuditLog.Add(new MutationAuditLogEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            EntityType = "CarbIntake",
            EntityId = row.Id,
            Action = "update",
            ActorSubjectId = Guid.CreateVersion7(),
            AuthType = PersonEdits.PersonAuthTypes[0],
            CreatedAt = Noon.AddHours(1),
            ChangesJson = JsonSerializer.Serialize(replaced),
        });
        await _context.SaveChangesAsync();
    }

    private Task<IReadOnlyList<DeletedCarbs>> AnswerAsync() => _repository.GetDeletedByPersonAsync(
        DataSources.TidepoolConnector, Noon.AddMinutes(-30), Noon.AddMinutes(30), TimeSpan.FromMinutes(5));

    private async Task<IEnumerable<(string?, DateTime, double)>> ReadAsync() =>
        (await AnswerAsync()).Select(row => (row.Carbs.LegacyId, row.Carbs.Timestamp, row.Carbs.Carbs));

    [Fact]
    public async Task OnlyWhatAPersonDeletedFromTheSourceInTheWindow()
    {
        await AddAsync("deleted");
        await AddAsync("live", minute: 6, deleted: false);
        await AddAsync("swept", minute: -6, byPerson: false);
        await AddAsync("of another source", source: DataSources.GlookoConnector);
        await AddAsync("later", minute: 31);

        (await ReadAsync()).Should().Equal(("deleted", Noon, 45));
    }

    /// <summary>The person deleted one of two entries of a meal at 14:00, and the other was stored then.</summary>
    [Theory]
    [InlineData(5, 45, 0, null, true, true)]
    [InlineData(5, 45, 0, 3, true, true)]
    [InlineData(5, 30, 0, 3, true, false)]
    [InlineData(6, 45, 0, 3, true, false)]
    [InlineData(5, 45, 0, 1, true, false)]
    [InlineData(5, 45, 3, null, true, false)]
    [InlineData(5, 45, 0, 3, false, false)]
    public async Task TheOtherStayed_WhenItWasStoredThenAndNoPersonDeletedIt(
        int minute, double carbs, int storedHour, int? deletedHour, bool otherSwept, bool stayed)
    {
        await AddAsync("deleted");
        await AddAsync("other", minute, carbs, deleted: deletedHour is not null, byPerson: !otherSwept, storedHour: storedHour, deletedHour: deletedHour ?? 0);

        (await AnswerAsync()).Single(row => row.Carbs.LegacyId == "deleted").OtherStayed.Should().Be(stayed);
    }

    [Fact]
    public async Task TheOtherStayed_AlsoWhenThePersonChangedItsCarbs()
    {
        await AddAsync("deleted");
        await AddAsync("kept", minute: 1, carbs: 30, deleted: false, edited: [nameof(CarbIntake.Carbs)]);

        (await AnswerAsync()).Should().ContainSingle().Which.OtherStayed.Should().BeTrue();
    }

    [Fact]
    public async Task NotARecordThatIsStoredAgain()
    {
        await AddAsync("again");
        await AddAsync("again", minute: 20, deleted: false);

        (await ReadAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARecordThatAPersonMoved_IsWhereTheSourceHadIt()
    {
        string[] both = [nameof(CarbIntake.Timestamp), nameof(CarbIntake.Carbs)];
        await LogEditAsync(
            await AddAsync("moved out", minute: 300, carbs: 20, edited: both),
            new { Timestamp = new { old = Noon.AddMinutes(5) }, Carbs = new { old = 45 } });
        await LogEditAsync(
            await AddAsync("moved in", minute: 10, edited: both), new { Timestamp = new { old = Noon.AddMinutes(300) } });

        (await ReadAsync()).Should().Equal(("moved out", Noon.AddMinutes(5), 45));
    }

    [Fact]
    public async Task NotAnEditedRecord_WhenTheLogNoLongerSaysWhatItWas()
    {
        await AddAsync("edited", edited: [nameof(CarbIntake.Carbs)]);

        (await ReadAsync()).Should().BeEmpty();
    }
}
