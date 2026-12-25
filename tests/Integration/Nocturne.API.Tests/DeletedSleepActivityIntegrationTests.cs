using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 PUT under the id of a night the person deleted, while the deleted session is kept and once the retention
/// purge has left only its blocks: the night of a ring refuses sleep and leaves the id free for an exercise, and
/// the night of an activity refuses both.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class DeletedSleepActivityIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string OriginalId = "5b00000000000000000000e1";
    private const string Ring = "Oura";
    private static readonly Guid RowId = Guid.Parse("0198a000-0000-7000-8000-0000000000e1");

    public static TheoryData<string, bool> Ids => new()
    {
        { OriginalId, false }, { OriginalId, true }, { RowId.ToString(), false }, { RowId.ToString(), true },
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task ExerciseUnderTheIdOfADeletedRingNight_IsStored(string id, bool purged)
    {
        await DeletedNightAsync(Ring, purged);

        var saved = await PutAsync(id, "Running");

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.Select(s => s.LegacyId).ToListAsync()).Should().Equal(id);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task SleepUnderTheIdOfADeletedRingNight_IsRefused(string id, bool purged)
    {
        await DeletedNightAsync(Ring, purged);

        (await PutAsync(id, "sleep")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SleepSessions.CountAsync()).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task AnythingUnderTheIdOfADeletedSleepActivity_IsRefused(string id, bool purged)
    {
        await DeletedNightAsync(ActivityStateSpanMapper.StoredSleepSessionSource, purged);

        (await PutAsync(id, "Running")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutAsync(id, "sleep")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SleepSessions.CountAsync() + await db.StateSpans.CountAsync()).Should().Be(0);
    }

    private Task<HttpResponseMessage> PutAsync(string id, string type) =>
        AuthenticatedClient.PutAsJsonAsync("/api/v1/activity", new
        {
            _id = id,
            type,
            duration = 45,
            created_at = DateTime.UtcNow.AddHours(-2).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        });

    private async Task DeletedNightAsync(string source, bool purged)
    {
        var at = DateTime.UtcNow.AddDays(-40);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var session = new SleepSessionEntity
            {
                Id = RowId,
                TenantId = Fixture.TenantId,
                OriginalId = OriginalId,
                Source = source,
                Type = "Overnight",
                DetectionMethod = "Auto",
                StartTime = at,
                EndTime = at.AddHours(8),
                DeletedAt = at.AddDays(1),
            };
            db.Add(session);
            db.Entry(session).Property("DeletedByUser").CurrentValue = true;
            await db.SaveChangesAsync();
        }

        if (!purged)
            return;

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var entity = db.Model.FindEntityType(typeof(SleepSessionEntity))!;
            var removed = await WithTenantScopeAsync(services =>
                services.GetRequiredService<INocturneDbContextFactory>().PurgeOlderThanAsync(
                    Fixture.TenantId, entity.GetTableName()!, "deleted_at", TimeSpan.FromDays(1), userDeleteBlocksOf: entity));
            removed.Should().Be(1);
        }
    }
}
