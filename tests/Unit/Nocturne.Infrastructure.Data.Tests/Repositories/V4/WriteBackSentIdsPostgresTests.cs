using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Which documents are proven to be Nocturne's upstream, and under which ids, on PostgreSQL under the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class WriteBackSentIdsPostgresTests(WriteBackSentIdsPostgresTests.Database database)
    : IClassFixture<WriteBackSentIdsPostgresTests.Database>, IAsyncLifetime
{
    private const string Pulled = DataSources.NightscoutConnector;

    private static readonly DateTime At = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly string _id = MongoObjectId.NewObjectId();

    public sealed class Database() : MigratedDatabase("write_back_sent_ids");

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"ids-{_tenant:N}", "write-back-sent-ids-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant);

    private DeviceStatusSentIds Statuses => new(new SuppliedContextFactory(Context), NullLogger<DeviceStatusSentIds>.Instance);

    private FoodSentIds Foods => new(new SuppliedContextFactory(Context), NullLogger<FoodSentIds>.Instance);

    private ProfileSentIds Profiles => new(new SuppliedContextFactory(Context), NullLogger<ProfileSentIds>.Instance);

    private async Task SaveAsync(params object[] rows)
    {
        await using var db = Context();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static Task SendAsync<T>(IWriteBackSentIds<T> ids, string id, bool nocturnes = true) =>
        ids.RecordSentAsync([new SentDocument(id, nocturnes)]);

    private static ApsSnapshotEntity Aps(string? legacyId, Guid? group, string? source = null, DateTime? deletedAt = null, string? sentId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = At,
        AidAlgorithm = "Loop",
        LegacyId = legacyId,
        CorrelationId = group,
        DataSource = source,
        DeletedAt = deletedAt,
        WriteBackSentId = sentId,
    };

    private static PumpSnapshotEntity Pump(string? legacyId, Guid? group, string? source = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = At,
        LegacyId = legacyId,
        CorrelationId = group,
        DataSource = source,
    };

    private static UploaderSnapshotEntity Uploader(string? legacyId, Guid? group) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = At,
        LegacyId = legacyId,
        CorrelationId = group,
    };

    private static DeviceStatusExtrasEntity Extras(Guid group, string? source = null) =>
        new() { Id = Guid.CreateVersion7(), Timestamp = At, CorrelationId = group, DataSource = source };

    private TherapySettingsEntity Settings(
        string? document, string name = "Default", string? source = null, DateTime? deletedAt = null, string? sentId = null) => new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = At,
            ProfileName = name,
            LegacyId = document is null ? null : $"{document}:{name}",
            DataSource = source,
            DeletedAt = deletedAt,
            WriteBackSentId = sentId,
        };

    private FoodEntity Food(string? source = null) => new() { Id = Guid.CreateVersion7(), OriginalId = _id, Name = "Oats", ExternalSource = source };

    /// <summary>What each row keeps, by its id, deleted ones included.</summary>
    private async Task<Dictionary<Guid, string?>> KeptAsync()
    {
        await using var db = Context();
        IQueryable<IWriteBackSentId>[] tables =
        [
            db.ApsSnapshots.IncludingDeleted(), db.PumpSnapshots.IncludingDeleted(), db.UploaderSnapshots.IncludingDeleted(),
            db.DeviceStatusExtras.IncludingDeleted(), db.Foods.IncludingDeleted(), db.TherapySettings.IncludingDeleted(),
        ];
        var kept = new Dictionary<Guid, string?>();
        foreach (var table in tables)
        {
            foreach (var row in await table.AsNoTracking().ToListAsync())
                kept[row.Id] = row.WriteBackSentId;
        }

        return kept;
    }

    [Fact]
    public async Task AStatus_IsKeptOnItsLiveSnapshots_AndOnNoOtherRow()
    {
        var group = Guid.CreateVersion7();
        var aps = Aps(_id, group);
        var pump = Pump(_id, group);
        var uploader = Uploader(null, group);
        var extras = Extras(group);
        var deleted = Aps(_id, group, deletedAt: At);
        var another = Pump(MongoObjectId.NewObjectId(), group);
        await SaveAsync(aps, pump, uploader, extras, deleted, another);

        await SendAsync(Statuses, _id);

        (await KeptAsync()).Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [aps.Id] = _id,
            [pump.Id] = _id,
            [uploader.Id] = _id,
            [extras.Id] = null,
            [deleted.Id] = null,
            [another.Id] = null,
        });
        (await Statuses.GetSentIdsAsync([_id])).Should().Equal(_id);
        (await Statuses.GetSentIdsAsync([another.LegacyId!])).Should().BeEmpty();
    }

    [Fact]
    public async Task AStatusWithoutALegacyId_IsNamedByItsAnchor_AndAStatusWithoutASnapshotByItsExtras()
    {
        var group = Guid.CreateVersion7();
        var pump = Pump(null, group);
        var uploader = Uploader(null, group);
        var alone = Extras(Guid.CreateVersion7());
        await SaveAsync(pump, uploader, alone);

        await SendAsync(Statuses, pump.Id.ToString());
        await SendAsync(Statuses, alone.Id.ToString());

        (await KeptAsync()).Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [pump.Id] = pump.Id.ToString(),
            [uploader.Id] = pump.Id.ToString(),
            [alone.Id] = alone.Id.ToString(),
        });
    }

    /// <summary>An edit that adds a snapshot keys it by the ObjectId of the row that anchored the status, and that is what is read afterwards.</summary>
    [Fact]
    public async Task AStatusWhoseIdAnEditChanged_IsFoundUnderBothIdsItWasSentUnder()
    {
        var group = Guid.CreateVersion7();
        var alone = Extras(group);
        await SaveAsync(alone);
        await SendAsync(Statuses, alone.Id.ToString());
        var key = MongoObjectId.FromGuid(alone.Id);
        await SaveAsync(Pump(key, group));

        await SendAsync(Statuses, key);

        (await Statuses.GetSentIdsAsync([key])).Should().BeEquivalentTo(alone.Id.ToString(), key);
    }

    /// <summary>An edit that takes the last snapshot leaves the extras, which serve the status by their own id from then on.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(Pulled, false)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    public async Task AStatusWhoseLastSnapshotAnEditTook_KeepsTheIdItWasSentUnder(string? source, bool proven)
    {
        var group = Guid.CreateVersion7();
        var extras = Extras(group);
        await SaveAsync(Aps(_id, group, source, deletedAt: At), extras);

        await SendAsync(Statuses, _id);
        await SendAsync(Statuses, _id);

        (await Statuses.GetSentIdsAsync([extras.Id.ToString()])).Should().Equal(proven ? [_id] : Array.Empty<string>());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("aaps", true)]
    [InlineData(Pulled, false)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    public async Task AStatusThatNeverHadASnapshot_IsProvenUnlessItsRowNamesASite(string? source, bool proven)
    {
        var alone = Extras(Guid.CreateVersion7(), source);
        await SaveAsync(alone);

        await SendAsync(Statuses, alone.Id.ToString());

        (await Statuses.GetSentIdsAsync([alone.Id.ToString()])).Should().HaveCount(proven ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APulledStatus_IsNotProven_UnlessOneOfItsRowsWasBefore(bool proven)
    {
        var group = Guid.CreateVersion7();
        var live = Pump(_id, group, Pulled);
        await SaveAsync(live, Aps(_id, group, deletedAt: At, sentId: proven ? _id : null));

        await SendAsync(Statuses, _id);

        (await KeptAsync())[live.Id].Should().Be(proven ? _id : null);
        (await Statuses.GetSentIdsAsync([_id])).Should().HaveCount(proven ? 1 : 0);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("myfitnesspal", true, true)]
    [InlineData(Pulled, true, false)]
    [InlineData(null, false, false)]
    public async Task AFood_IsProvenByASendThatIsNocturnes_OfARowNoPullStored(string? source, bool nocturnes, bool proven)
    {
        var food = Food(source);
        await SaveAsync(food);

        await SendAsync(Foods, _id, nocturnes);

        (await Foods.GetSentIdsAsync([_id])).Should().HaveCount(proven ? 1 : 0);
    }

    [Fact]
    public async Task AFoodWithoutAnObjectId_IsNamedByItsRow()
    {
        var food = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats" };
        await SaveAsync(food, Food());

        await SendAsync(Foods, food.Id.ToString());

        (await Foods.GetSentIdsAsync([food.Id.ToString()])).Should().Equal(food.Id.ToString());
        (await Foods.GetSentIdsAsync([_id])).Should().BeEmpty();
    }

    [Fact]
    public async Task AProfile_IsKeptOnEveryLiveRowOfItsDocument_AndStaysProvenWhenAPullClaimsIt()
    {
        var weekday = Settings(_id);
        var weekend = Settings(_id, "Weekend");
        var other = Settings(MongoObjectId.NewObjectId());
        await SaveAsync(weekday, weekend, other);
        await SendAsync(Profiles, _id);
        await using (var db = Context())
            await db.TherapySettings.ExecuteUpdateAsync(u => u.SetProperty(e => e.DataSource, Pulled));
        var added = Settings(_id, "Sport", Pulled);
        await SaveAsync(added);

        await SendAsync(Profiles, _id, nocturnes: false);

        (await KeptAsync()).Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [weekday.Id] = _id,
            [weekend.Id] = _id,
            [added.Id] = _id,
            [other.Id] = null,
        });
    }

    /// <summary>Upstream may still hold the original of a document deleted here, which a create of its id then replaces.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProfileCreatedAgainAfterADelete_IsProvenOnlyUnderAnIdNoOriginalHas(bool uuid)
    {
        var document = uuid ? Guid.CreateVersion7().ToString() : _id;
        await SaveAsync(Settings(document, deletedAt: At), Settings(document));

        await SendAsync(Profiles, document);

        (await Profiles.GetSentIdsAsync([document])).Should().HaveCount(uuid ? 1 : 0);
    }

    private static readonly DateTime SinceStored = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The delete was committed while the first send of the document was on its way.</summary>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(Pulled, true, false)]
    public async Task ADeletedFoodAndProfile_AreProvenByTheSendOfTheirCreateAlone(string? source, bool nocturnes, bool proven)
    {
        var food = Food(source);
        food.DeletedAt = SinceStored;
        var weekday = Settings(_id, source: source, deletedAt: SinceStored);
        var weekend = Settings(_id, "Weekend", deletedAt: SinceStored);
        await SaveAsync(food, weekday, weekend);

        await SendAsync(Foods, _id, nocturnes);
        await SendAsync(Profiles, _id, nocturnes);

        (await KeptAsync()).Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [food.Id] = proven ? _id : null,
            [weekday.Id] = proven ? _id : null,
            [weekend.Id] = proven ? _id : null,
        });
        (await Foods.GetSentIdsAsync([_id])).Should().HaveCount(proven ? 1 : 0);
        (await Profiles.GetSentIdsAsync([_id])).Should().HaveCount(proven ? 1 : 0);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(Pulled, false)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    public async Task ADeletedStatus_IsProvenByItsSend_UnlessItCameFromASite(string? source, bool proven)
    {
        var group = Guid.CreateVersion7();
        var extras = Extras(group);
        extras.DeletedAt = At;
        await SaveAsync(Aps(_id, group, source, deletedAt: At), extras);

        await SendAsync(Statuses, _id);

        (await Statuses.GetSentIdsAsync([_id])).Should().Equal(proven ? [_id] : Array.Empty<string>());
    }

    /// <summary>One profile of the document was deleted by its name while the create of the document was sent.</summary>
    [Fact]
    public async Task AProfileDocumentThatLostAProfileDuringItsCreate_IsProvenOnTheRowsLeft()
    {
        var deleted = Settings(_id, deletedAt: SinceStored);
        var left = Settings(_id, "Weekend");
        await SaveAsync(deleted, left);

        await SendAsync(Profiles, _id);

        (await KeptAsync()).Should().BeEquivalentTo(new Dictionary<Guid, string?> { [deleted.Id] = null, [left.Id] = _id });
    }

    [Fact]
    public async Task AProfileDocumentThatLostAPulledProfile_IsNotProven()
    {
        await SaveAsync(Settings(_id, source: Pulled, deletedAt: SinceStored), Settings(_id, "Weekend"));

        await SendAsync(Profiles, _id);

        (await Profiles.GetSentIdsAsync([_id])).Should().BeEmpty();
    }

    /// <summary>The first of the two may have been the original of another writer, which the create replaced upstream.</summary>
    [Fact]
    public async Task AProfileCreatedAgainAndDeletedDuringItsSend_IsNotProven()
    {
        await SaveAsync(Settings(_id, deletedAt: At), Settings(_id, deletedAt: SinceStored));

        await SendAsync(Profiles, _id);

        (await Profiles.GetSentIdsAsync([_id])).Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyADocumentNoLiveProfileIsLeftIn_IsEmptied()
    {
        var shared = MongoObjectId.NewObjectId();
        var unproven = MongoObjectId.NewObjectId();
        await SaveAsync(
            Settings(_id, deletedAt: At, sentId: _id), Settings(_id, "Weekend", deletedAt: At),
            Settings(shared, deletedAt: At, sentId: shared), Settings(shared, "Weekend", sentId: shared),
            Settings(unproven, deletedAt: At));
        await using var db = Context();

        (await ProfileSentIds.OfEmptiedDocumentsAsync(db, [_id, shared, unproven], default)).Should().Equal(_id);
    }

    /// <summary>A v3 history client pages on the update time, so a stamp that moved it would send it the record again.</summary>
    [Fact]
    public async Task AStamp_IsNoChangeOfTheRecord()
    {
        await SaveAsync(Aps(_id, null), Food(), Settings(_id));
        await using var db = Context();
        async Task<(DateTime, DateTime, DateTime, int)> StateAsync() => (
            await db.ApsSnapshots.Select(e => e.SysUpdatedAt).SingleAsync(), await db.Foods.Select(e => e.SysUpdatedAt).SingleAsync(),
            await db.TherapySettings.Select(e => e.SysUpdatedAt).SingleAsync(), await db.MutationAuditLog.CountAsync());
        var before = await StateAsync();

        await SendAsync(Statuses, _id);
        await SendAsync(Foods, _id);
        await SendAsync(Profiles, _id);

        (await KeptAsync()).Values.Should().AllBe(_id);
        (await StateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task AStoreThatFails_DoesNotFailTheSend()
    {
        var gone = new FoodSentIds(
            new SuppliedContextFactory(() => throw new NpgsqlException("gone")), NullLogger<FoodSentIds>.Instance);

        await gone.Invoking(ids => SendAsync(ids, _id)).Should().NotThrowAsync();
    }
}
