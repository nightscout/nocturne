using FluentAssertions;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

[Trait("Category", "Unit")]
public class SoftDeleteDedupExtensionsTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly NocturneDbContext _ctx;

    public SoftDeleteDedupExtensionsTests()
    {
        _ctx = TestDbContextFactory.CreateInMemoryContext();
        _ctx.TenantId = TenantA;
    }

    public void Dispose() { _ctx.Dispose(); GC.SuppressFinalize(this); }

    // Blocking is decided from the deleted_by_user flag carried on the row (the audit
    // interceptor / bulk-delete helpers set it at delete time). deletedByUser only
    // applies to soft-deleted rows.
    private TempBasalEntity SeedTempBasal(string legacyId, bool softDeleted, bool deletedByUser = false)
    {
        var entity = new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            LegacyId = legacyId,
            Timestamp = DateTime.UtcNow,
            Origin = "Manual",
            DeletedAt = softDeleted ? DateTime.UtcNow.AddHours(-1) : null,
        };
        _ctx.TempBasals.Add(entity);
        _ctx.Entry(entity).Property("DeletedByUser").CurrentValue = deletedByUser;
        _ctx.SaveChanges();
        return entity;
    }

    private string TableOf<TEntity>() => _ctx.Model.FindEntityType(typeof(TEntity))!.GetTableName()!;

    private void SeedBlock(string table, string kind, string key)
    {
        _ctx.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantA,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DeletedAt = DateTime.UtcNow,
        });
        _ctx.SaveChanges();
    }

    private CarbIntakeEntity Carbs(string legacyId, string? clientIdsJson) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantA,
        LegacyId = legacyId,
        Timestamp = DateTime.UtcNow,
        Carbs = 30,
        AdditionalPropertiesJson = clientIdsJson,
    };

    [Theory]
    [InlineData("""{"NSCLIENT_ID":"a"}""", true)]
    [InlineData("""{"uuid":"u","NSCLIENT_ID":"a"}""", true)]
    [InlineData("""{"NSCLIENT_ID":"b"}""", false)]
    [InlineData("""{"id":"x","NSCLIENT_ID":"b","uuid":"y"}""", false)]
    [InlineData(null, true)]
    public async Task AUserTombstoneUnderASyntheticId_BlocksOnlyTheSameClientRecord(string? incoming, bool blocked)
    {
        SeedUserTombstone("syn-shared", """{"NSCLIENT_ID":"a"}""");

        var blocks = await _ctx.GetBlockingLegacyIdsAsync([Carbs("syn-shared", incoming)]);

        blocks.Held.Contains("syn-shared").Should().Be(blocked);
    }

    [Fact]
    public async Task ABatchWithAnUploadWithoutClientIds_StillLetsAnotherClientRecordPassATombstone()
    {
        SeedUserTombstone("syn-shared", """{"NSCLIENT_ID":"a"}""");

        var blocks = await _ctx.GetBlockingLegacyIdsAsync(
            [Carbs("syn-shared", """{"NSCLIENT_ID":"b"}"""), Carbs("syn-other", null)]);

        blocks.Held.Should().BeEmpty("the other client record passes the tombstone, and nothing holds the other id");
    }

    [Fact]
    public async Task ALiveRowOfAnotherClientRecord_DoesNotHoldTheIdAgainstAUserTombstoneOfThisOne()
    {
        SeedUserTombstone("syn-shared", """{"id":"a"}""");
        _ctx.CarbIntakes.Add(Carbs("syn-shared", """{"id":"b"}"""));
        _ctx.SaveChanges();

        var blocks = await _ctx.GetBlockingLegacyIdsAsync([Carbs("syn-shared", """{"id":"a"}""")]);

        blocks.DeletedByUser.Should().Equal("syn-shared");
    }

    [Fact]
    public async Task AnErasedRecordsBlock_HoldsItsIdAsAUserDelete_BesideALiveRowOfAnotherClientRecord()
    {
        SeedBlock(TableOf<CarbIntakeEntity>(), RecreationBlockKind.LegacyId, "syn-shared");
        _ctx.CarbIntakes.Add(Carbs("syn-shared", """{"id":"b"}"""));
        _ctx.SaveChanges();

        var blocks = await _ctx.GetBlockingLegacyIdsAsync([Carbs("syn-shared", """{"id":"a"}""")]);

        blocks.DeletedByUser.Should().Equal("syn-shared");
    }

    [Theory]
    [InlineData("""{"id":"b"}""")]
    [InlineData("""{"id":"c"}""")]
    public async Task ALiveRow_HoldsTheIdWhenNoTombstoneOfThisRecordIsThere(string incoming)
    {
        SeedUserTombstone("syn-shared", """{"id":"a"}""");
        _ctx.CarbIntakes.Add(Carbs("syn-shared", """{"id":"b"}"""));
        _ctx.SaveChanges();

        var blocks = await _ctx.GetBlockingLegacyIdsAsync([Carbs("syn-shared", incoming)]);

        (blocks.Held.Contains("syn-shared"), blocks.DeletedByUser.Count).Should().Be((true, 0));
    }

    private void SeedUserTombstone(string legacyId, string clientIdsJson)
    {
        var tombstone = Carbs(legacyId, clientIdsJson);
        tombstone.DeletedAt = DateTime.UtcNow.AddHours(-1);
        _ctx.CarbIntakes.Add(tombstone);
        _ctx.Entry(tombstone).Property("DeletedByUser").CurrentValue = true;
        _ctx.SaveChanges();
    }

    [Fact]
    public async Task StoredBlock_BlocksAsAUserDeleteDoes()
    {
        SeedBlock(TableOf<TempBasalEntity>(), RecreationBlockKind.LegacyId, "erased-1");

        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "erased-1", "other" });

        blocked.Held.Should().Equal("erased-1");
        blocked.DeletedByUser.Should().Equal("erased-1");
    }

    [Fact]
    public async Task StoredBlock_OfAnotherTableOrKind_DoesNotBlock()
    {
        SeedBlock(TableOf<BolusEntity>(), RecreationBlockKind.LegacyId, "erased-1");
        SeedBlock(TableOf<TempBasalEntity>(), RecreationBlockKind.OriginalId, "erased-1");

        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "erased-1" });

        blocked.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task StoredBlock_OnACorrelation_Blocks()
    {
        var correlation = Guid.CreateVersion7();
        SeedBlock(TableOf<TempBasalEntity>(), RecreationBlockKind.CorrelationId, correlation.ToString());

        var blocked = await _ctx.GetBlockingCorrelationIdsAsync<TempBasalEntity>(new HashSet<Guid> { correlation });

        blocked.DeletedByUser.Should().Equal(correlation);
    }

    [Theory]
    [InlineData("loop", "abc", "loop|abc")]
    [InlineData(null, "abc", null)]
    [InlineData("", "abc", null)]
    [InlineData("loop", null, null)]
    [InlineData("loop", "", null)]
    public void SyncKey_JoinsBothHalvesOrIsNone(string? dataSource, string? syncIdentifier, string? key) =>
        SoftDeleteDedupExtensions.SyncKey(dataSource, syncIdentifier).Should().Be(key);

    [Fact]
    public async Task ActiveRow_AlwaysBlocks()
    {
        SeedTempBasal("legacy-1", softDeleted: false);
        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "legacy-1" });
        blocked.Held.Should().Contain("legacy-1");
        blocked.DeletedByUser.Should().BeEmpty("a live row means the record is already stored");
    }

    [Fact]
    public async Task SoftDeleted_SystemDelete_DoesNotBlock()
    {
        SeedTempBasal("legacy-1", softDeleted: true, deletedByUser: false);
        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "legacy-1" });
        blocked.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task SoftDeleted_UserDelete_Blocks()
    {
        SeedTempBasal("legacy-1", softDeleted: true, deletedByUser: true);
        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "legacy-1" });
        blocked.Held.Should().Contain("legacy-1");
        blocked.DeletedByUser.Should().ContainSingle();
    }

    [Fact]
    public async Task UserTombstoneBesideLiveRow_IsNotCountedAsDeleted()
    {
        SeedTempBasal("legacy-1", softDeleted: true, deletedByUser: true);
        SeedTempBasal("legacy-1", softDeleted: false);

        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "legacy-1" });

        blocked.Held.Should().BeEquivalentTo(["legacy-1"]);
        blocked.DeletedByUser.Should().BeEmpty();
    }

    [Fact]
    public async Task EmptyInput_ReturnsEmpty()
    {
        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string>());
        blocked.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownLegacyId_DoesNotBlock()
    {
        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(new HashSet<string> { "legacy-unknown" });
        blocked.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task MixedBatch_OnlyBlocksBlockingOnes()
    {
        SeedTempBasal("legacy-active", softDeleted: false);
        SeedTempBasal("legacy-system", softDeleted: true, deletedByUser: false);
        SeedTempBasal("legacy-user", softDeleted: true, deletedByUser: true);

        var blocked = await _ctx.GetBlockingLegacyIdsAsync<TempBasalEntity>(
            new HashSet<string> { "legacy-active", "legacy-system", "legacy-user", "legacy-unknown" });

        blocked.Held.Should().BeEquivalentTo(new[] { "legacy-active", "legacy-user" });
        blocked.DeletedByUser.Should().ContainSingle();
    }

    private DeviceStatusExtrasEntity SeedDeviceStatusExtras(Guid correlationId, bool softDeleted, bool deletedByUser = false)
    {
        var entity = new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            CorrelationId = correlationId,
            Timestamp = DateTime.UtcNow,
            ExtrasJson = "{}",
            DeletedAt = softDeleted ? DateTime.UtcNow.AddHours(-1) : null,
        };
        _ctx.DeviceStatusExtras.Add(entity);
        _ctx.Entry(entity).Property("DeletedByUser").CurrentValue = deletedByUser;
        _ctx.SaveChanges();
        return entity;
    }

    [Fact]
    public async Task CorrelationId_ActiveRow_AlwaysBlocks()
    {
        var corrId = Guid.NewGuid();
        SeedDeviceStatusExtras(corrId, softDeleted: false);

        var blocked = await _ctx.GetBlockingCorrelationIdsAsync(new HashSet<Guid> { corrId });

        blocked.Held.Should().Contain(corrId);
    }

    [Fact]
    public async Task CorrelationId_SystemSoftDeleted_DoesNotBlock()
    {
        var corrId = Guid.NewGuid();
        SeedDeviceStatusExtras(corrId, softDeleted: true, deletedByUser: false);

        var blocked = await _ctx.GetBlockingCorrelationIdsAsync(new HashSet<Guid> { corrId });

        blocked.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task CorrelationId_UserSoftDeleted_Blocks()
    {
        var corrId = Guid.NewGuid();
        SeedDeviceStatusExtras(corrId, softDeleted: true, deletedByUser: true);

        var blocked = await _ctx.GetBlockingCorrelationIdsAsync(new HashSet<Guid> { corrId });

        blocked.Held.Should().Contain(corrId);
        blocked.DeletedByUser.Should().ContainSingle();
    }
}
