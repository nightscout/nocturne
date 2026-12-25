using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A block of a profile key is held under either case of its document id.</summary>
public class RecreationBlockStoreDocumentCaseTests : ProfileDocumentCaseFixture
{
    [Fact]
    public async Task ARecreationBlockOfAProfileKeyIsHeldUnderEitherCaseOfItsDocumentId_AndOnlyOfAKindThatIsALegacyId()
    {
        var table = _context.Model.FindEntityType(typeof(TherapySettingsEntity))!.GetTableName()!;
        foreach (var kind in new[] { RecreationBlockKind.LegacyId, RecreationBlockKind.OriginalId })
            _context.RecreationBlocks.Add(new RecreationBlockEntity { TenantId = TenantId, RecordTable = table, KeyKind = kind, Key = Uuid + ":Night" });
        await _context.SaveChangesAsync();

        (await _context.HeldKeysAsync<TherapySettingsEntity>(RecreationBlockKind.LegacyId, [Upper + ":Night"])).Should().Equal(Upper + ":Night");
        (await _context.HeldKeysAsync<TherapySettingsEntity>(RecreationBlockKind.OriginalId, [Upper + ":Night"])).Should().BeEmpty();
        (await _context.BlockedDocumentIdsAsync<TherapySettingsEntity>([Uuid])).Should().Equal(Uuid);
        (await _context.BlockedDocumentIdsAsync<TherapySettingsEntity>([Upper])).Should().Equal(Uuid);
        (await _context.BlockedDocumentIdsAsync<TherapySettingsEntity>()).Should().Equal(Uuid);
    }
}
