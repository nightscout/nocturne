using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A connector sends every food of its source on each sync. One a person deleted stays deleted, whoever
/// started the sync, while an app's create of it restores it, as in Nightscout.
/// </summary>
[Trait("Category", "Unit")]
public class DeletedFoodPublishTests : IDisposable
{
    private const string Apple = "5f8d0d55b54764421b7156c3";
    private const string Bread = "5f8d0d55b54764421b7156c4";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db =
        TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor());
    private readonly NocturneDbContext _context;
    private readonly AuditContext _audit = new() { SubjectId = Guid.CreateVersion7(), AuthType = nameof(AuthType.SessionCookie) };
    private readonly PublishSkipTally _skips = new();
    private readonly Mock<IDataEventSink<Food>> _events = new();
    private readonly Mock<IRecordChangePublisher> _changes = new();
    private readonly FoodService _foods;

    public DeletedFoodPublishTests()
    {
        _context = _db.CreateContext();
        _context.AttributedTo(_audit);
        _foods = new FoodService(
            new FoodRepository(_context.AsFactory(), NullLogger<FoodRepository>.Instance, _changes.Object),
            PurifyingMetadataPublisher.Processing, _events.Object, _audit, NullLogger<FoodService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFoodAPersonDeleted_StaysDeletedAtTheNextSync(bool scheduled)
    {
        await SyncAsync(Pulled(Apple, "Apple", 10), Pulled(Bread, "Bread", 20));
        (await _foods.DeleteFoodAsync(Apple)).Should().BeTrue();
        Forget();
        if (scheduled)
            _audit.AttributeToSystem("connector:test");

        await SyncAsync(Pulled(Apple, "Apple pie", 40), Pulled(Bread, "Bread", 25));

        var apple = await StoredAsync(Apple);
        apple.DeletedAt.Should().NotBeNull();
        (apple.Name, apple.Carbs).Should().Be(("Apple", 10));
        (await StoredAsync(Bread)).Carbs.Should().Be(25);
        AnnouncedFoods().Should().Equal(Bread);
        PublishedFoods().Should().Equal(Bread);
        _skips.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task ABatchThatNamesADeletedFoodTwice_LeavesItAsItWasAndCountsItOnce()
    {
        await SyncAsync(Pulled(Apple, "Apple", 10));
        await _foods.DeleteFoodAsync(Apple);
        Forget();

        await SyncAsync(Pulled(Apple, "Apple", 11), Pulled(Apple, "Apple", 12));

        var apple = await StoredAsync(Apple);
        apple.DeletedAt.Should().NotBeNull();
        apple.Carbs.Should().Be(10);
        AnnouncedFoods().Should().BeEmpty();
        _skips.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task ASyncThatAlsoDeletesAFood_LeavesTheOneAPersonDeleted()
    {
        await SyncAsync(Pulled(Apple, "Apple", 10), Pulled(Bread, "Bread", 20));
        await _foods.DeleteFoodAsync(Apple);
        Forget();
        var gone = Pulled(Bread, "Bread", 20);
        gone.IsValid = false;

        await SyncAsync(Pulled(Apple, "Apple", 10), gone);

        (await StoredAsync(Apple)).DeletedAt.Should().NotBeNull();
        (await StoredAsync(Bread)).DeletedAt.Should().NotBeNull();
        AnnouncedFoods().Should().BeEmpty();
        _skips.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task AFoodTheSourceDeleted_ComesBackWithTheSource()
    {
        await SyncAsync(Pulled(Apple, "Apple", 10));
        var gone = Pulled(Apple, "Apple", 10);
        gone.IsValid = false;
        await SyncAsync(gone);
        (await StoredAsync(Apple)).DeletedAt.Should().NotBeNull();

        await SyncAsync(Pulled(Apple, "Apple", 12));

        var apple = await StoredAsync(Apple);
        apple.DeletedAt.Should().BeNull();
        apple.Carbs.Should().Be(12);
        _skips.SkippedDeleted.Should().Be(0);
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, false)]
    [InlineData(AuthType.ApiKey, false)]
    [InlineData(AuthType.OAuthAccessToken, false)]
    [InlineData(AuthType.ApiKey, true)]
    public async Task ACreateOfADeletedFoodByAnyoneButTheSystem_RestoresIt(AuthType auth, bool inUploaderBatch)
    {
        await SyncAsync(Pulled(Apple, "Apple", 10));
        await _foods.DeleteFoodAsync(Apple);
        Forget();
        _audit.AuthType = auth.ToString();
        _audit.TokenId = Guid.CreateVersion7();
        using var batch = inUploaderBatch ? SystemAuditScope.Push(_audit, keepWriter: true) : null;

        var written = await _foods.CreateFoodAsync([new Food { Id = Apple, Name = "Apple", Carbs = 12 }], FoodWriteMode.Legacy);

        written.Should().ContainSingle().Which.IsValid.Should().BeNull();
        written.SkippedDeleted.Should().Be(0);
        (await StoredAsync(Apple)).DeletedAt.Should().BeNull();
        AnnouncedFoods().Should().Equal(Apple);
    }

    [Fact]
    public async Task ALiveFoodBesideADeletedOneOfItsId_IsTheOneASyncWrites()
    {
        var deleted = RecordIdKey(Apple);
        _context.Foods.Add(new FoodEntity { Id = deleted, TenantId = TenantId, OriginalId = Apple, Name = "Apple", Carbs = 10 });
        await _context.SaveChangesAsync();
        await _foods.DeleteFoodAsync(Apple);
        _context.Foods.Add(new FoodEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, OriginalId = Apple, Name = "Apple", Carbs = 10 });
        await _context.SaveChangesAsync();
        Forget();

        await SyncAsync(Pulled(Apple, "Apple", 12));

        _context.Foods.AsNoTracking().Should().ContainSingle().Which.Carbs.Should().Be(12);
        _skips.SkippedDeleted.Should().Be(0);
    }

    [Fact]
    public async Task AnErasedFood_IsNotAnnouncedAtTheNextSync()
    {
        await BlockAsync(Apple);
        Forget();

        await SyncAsync(Pulled(Apple, "Apple", 10));

        _context.Foods.IncludingDeleted().Should().BeEmpty();
        AnnouncedFoods().Should().BeEmpty();
        _skips.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task ASweptFoodThatABlockHolds_StaysDeleted()
    {
        await SyncAsync(Pulled(Apple, "Apple", 10));
        var gone = Pulled(Apple, "Apple", 10);
        gone.IsValid = false;
        await SyncAsync(gone);
        await BlockAsync(Apple);
        Forget();

        await SyncAsync(Pulled(Apple, "Apple", 12));

        (await StoredAsync(Apple)).DeletedAt.Should().NotBeNull();
        AnnouncedFoods().Should().BeEmpty();
        _skips.SkippedDeleted.Should().Be(1);
    }

    private static Guid RecordIdKey(string id) => Nocturne.Infrastructure.Data.Mappers.RecordIdKey.ParseIdToGuid(id);

    private async Task BlockAsync(string originalId)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = "foods",
            KeyKind = RecreationBlockKind.OriginalId,
            Key = originalId,
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
    }

    private static Food Pulled(string id, string name, double carbs) =>
        new() { Id = id, Name = name, Carbs = carbs, DataSource = DataSources.NightscoutConnector };

    private async Task SyncAsync(params Food[] foods)
    {
        var publisher = PurifyingMetadataPublisher.Create(foods: _foods, audit: _audit, skips: _skips);
        (await publisher.PublishFoodAsync(foods, DataSources.NightscoutConnector, WriteOrigin.Live)).Should().BeTrue();
    }

    private void Forget()
    {
        _context.ChangeTracker.Clear();
        _events.Invocations.Clear();
        _changes.Invocations.Clear();
    }

    private Task<FoodEntity> StoredAsync(string id) =>
        _context.Foods.IncludingDeleted().AsNoTracking().SingleAsync(f => f.OriginalId == id);

    private IEnumerable<string?> AnnouncedFoods() =>
        _events.Invocations.Where(i => i.Method.Name == nameof(IDataEventSink<Food>.OnCreatedAsync))
            .SelectMany(i => (IReadOnlyList<Food>)i.Arguments[0]!).Select(f => f.Id);

    private IEnumerable<string?> PublishedFoods() =>
        _changes.Invocations.Select(i => i.Arguments[0]).OfType<RecordsChanged>()
            .SelectMany(c => c.Changes).SelectMany(c => c.Created.Concat(c.Updated)).Cast<Food>().Select(f => f.Id);
}
