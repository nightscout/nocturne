using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class ProfileActivationWithoutSnapshotTests
{
    [Fact]
    public async Task ItCarriesEveryFieldTheWholeActivationDoes_ExceptTheTwoItLeavesOut()
    {
        var tenant = Guid.CreateVersion7();
        using var db = TestDbContextFactory.CreateSqliteWithTenant(tenant, "tenant");
        var repository = new ProfileActivationRepository(
            db.ContextFactory.AsNocturneFactory(), Mock.Of<IAuditContext>(), NullLogger<ProfileActivationRepository>.Instance);
        var at = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var requested = await repository.CreateAsync(new ProfileActivation
        {
            StartTimestamp = at.AddDays(-2), EndTimestamp = at.AddDays(-1), BaseProfileName = "Weekday",
        }, WriteOrigin.Live);
        await repository.CreateAsync(new ProfileActivation
        {
            StartTimestamp = at,
            EndTimestamp = at.AddHours(2),
            UtcOffset = 60,
            Device = "device",
            App = "app",
            DataSource = "source",
            CorrelationId = Guid.NewGuid(),
            LegacyId = "legacy",
            Phase = ProfileActivationPhase.Effective,
            Origin = ProfileActivationOrigin.User,
            BaseProfileName = "Weekday",
            Percentage = 120,
            TimeshiftMs = 3_600_000,
            RequestedDurationMs = 7_200_000,
            RequestedActivationId = requested.Id,
            SnapshotIsCustomized = true,
            Snapshot = new ProfileActivationSnapshot { Basal = [new ScheduleEntry { Value = 1 }] },
            EnteredBy = "person",
            EndedAt = at.AddHours(1),
            EndedBy = "somebody",
            SyncIdentifier = "sync",
            AdditionalProperties = new() { ["reason"] = "a run" },
        }, WriteOrigin.Live);

        var whole = (await repository.GetOverlappingAsync(at, at.AddHours(1), 10)).Single();
        var lean = (await repository.GetOverlappingWithoutSnapshotsAsync(at, at.AddHours(1), 10)).Single();

        string[] leftOut = [nameof(ProfileActivation.Snapshot), nameof(ProfileActivation.AdditionalProperties)];
        foreach (var property in typeof(ProfileActivation).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (leftOut.Contains(property.Name))
                property.GetValue(lean).Should().BeNull(property.Name);
            else
                property.GetValue(lean).Should().Be(property.GetValue(whole), property.Name);
        }

        whole.Snapshot!.Basal.Should().ContainSingle();
    }
}
