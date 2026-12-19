using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A save, and a read of another table, under the case rule of its table.</summary>
public class NocturneDbContextDocumentCaseTests : ProfileDocumentCaseFixture
{
    [Fact]
    public async Task ASaveStoresTheDocumentIdOfAProfileKeyInLowerCaseAndItsStoreAsSent_AndAnotherTablesKeyAsItIs()
    {
        _context.TherapySettings.Add(Settings(Upper + ":Weekday-ABC"));
        _context.BasalSchedules.Add(new BasalScheduleEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = Upper + ":Night-ABC", ProfileName = "Night-ABC" });
        _context.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Upper + ":Meter-ABC",
            DataSource = "meter",
            CorrelationId = Guid.CreateVersion7(),
            Timestamp = DateTime.UtcNow,
            Glucose = 100,
        });
        await _context.SaveChangesAsync();

        (await StoredAsync("therapy_settings")).Should().Equal(Uuid + ":Weekday-ABC");
        (await StoredAsync("basal_schedules")).Should().Equal(Uuid + ":Night-ABC");
        (await StoredAsync("bg_checks")).Should().Equal([Upper + ":Meter-ABC"], "a key that is not a profile document's is not read as one");
    }

    [Fact]
    public async Task AnotherTablesKeyIsReadAsStoredWhateverItsCase()
    {
        var id = Guid.CreateVersion7();
        _context.BGChecks.Add(new BGCheckEntity
        {
            Id = id,
            TenantId = TenantId,
            LegacyId = Uuid + ":Meter-ABC",
            DataSource = "meter",
            CorrelationId = Guid.CreateVersion7(),
            Timestamp = DateTime.UtcNow,
            Glucose = 100,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE bg_checks SET legacy_id = {0}", Upper + ":Meter-ABC");

        (await _context.BGChecks.AsNoTracking().SingleAsync()).LegacyId.Should().Be(Upper + ":Meter-ABC");
    }
}
