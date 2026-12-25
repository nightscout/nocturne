using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>The name <see cref="AlertExcursionEventLog.ReadAsync"/> gives a member who acted on an alarm.</summary>
[Trait("Category", "Unit")]
public class AlertExcursionEventMemberNameTests
{
    /// <summary>A chat acknowledgement stores no label; a signed-in one stores the name of that day.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Alex (then)")]
    public async Task The_one_member_who_acted_is_named_as_they_are_now(string? label)
    {
        var store = $"event_member_{Guid.NewGuid()}";
        var tenant = Guid.NewGuid();
        var excursion = Guid.NewGuid();
        var member = Guid.NewGuid();
        await using (var seed = TestDbContextFactory.CreateInMemoryContext(store))
        {
            seed.TenantId = tenant;
            seed.Subjects.Add(new SubjectEntity { Id = member, Name = "Alex" });
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Acknowledged,
                new AlertActor(AlertActorKind.Member, member, label), new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc));
            await seed.SaveChangesAsync();
        }
        await using var db = TestDbContextFactory.CreateInMemoryContext(store);
        db.TenantId = tenant;

        var events = await AlertExcursionEventLog.ReadAsync(db, [excursion], CancellationToken.None);

        events.Should().ContainSingle().Which.ActorName.Should().Be("Alex");
    }
}
