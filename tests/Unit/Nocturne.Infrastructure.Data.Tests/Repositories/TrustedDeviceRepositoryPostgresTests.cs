using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A write of a subject's trusted devices that waits for another removal of them, on PostgreSQL as the
/// runtime role: once the removal commits, the write finds no row and says so.
/// </summary>
[Trait("Category", "Integration")]
public class TrustedDeviceRepositoryPostgresTests(TrustedDeviceRepositoryPostgresTests.Database database)
    : IClassFixture<TrustedDeviceRepositoryPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("trusted_device_repository");

    public enum Write
    {
        RemoveAll,
        Remove,
        MarkUsed,
    }

    private SuppliedContextFactory Contexts() => new(() => TestContexts.Context(database.AppConnectionString));

    private TrustedDeviceRepository Devices() => new(Contexts());

    private Task<Guid> SubjectAsync() =>
        new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"devices-{Guid.NewGuid():N}"), Ct);

    private async Task<Guid> TrustAsync(Guid subjectId)
    {
        var id = Guid.CreateVersion7();
        await using var db = TestContexts.Context(database.AppConnectionString);
        db.TrustedDevices.Add(new TrustedDeviceEntity
        {
            Id = id,
            SubjectId = subjectId,
            TokenHash = id.ToString("N"),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    /// <returns>How many devices the write says it found.</returns>
    private async Task<int> WriteAsync(Write write, Guid subjectId, Guid deviceId)
    {
        switch (write)
        {
            case Write.RemoveAll:
                return await Devices().RemoveAllAsync(subjectId, Ct);
            case Write.Remove:
                return await Devices().RemoveAsync(deviceId, subjectId, Ct) ? 1 : 0;
            case Write.MarkUsed:
                return await Devices().MarkUsedAsync(deviceId, DateTime.UtcNow, Ct) ? 1 : 0;
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    [Theory]
    [InlineData(Write.RemoveAll)]
    [InlineData(Write.Remove)]
    [InlineData(Write.MarkUsed)]
    public async Task A_write_that_waits_for_a_removal_finds_no_device_and_does_not_fail(Write write)
    {
        var subjectId = await SubjectAsync();
        var deviceId = await TrustAsync(subjectId);
        await using var removing = TestContexts.Context(database.AppConnectionString);
        await using var uncommitted = await removing.Database.BeginTransactionAsync(Ct);
        (await removing.TrustedDevices.Where(d => d.SubjectId == subjectId).ExecuteDeleteAsync(Ct)).Should().Be(1);

        var waiting = WriteAsync(write, subjectId, deviceId);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, waiting);
        await uncommitted.CommitAsync(Ct);

        (await waiting.WaitAsync(Eventually.DefaultPatience)).Should().Be(0);
        (await Devices().ListAsync(subjectId, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Marking_a_stored_device_as_used_records_the_time_and_says_it_was_found()
    {
        var subjectId = await SubjectAsync();
        var deviceId = await TrustAsync(subjectId);

        (await WriteAsync(Write.MarkUsed, subjectId, deviceId)).Should().Be(1);

        (await Devices().ListAsync(subjectId, Ct)).Should().ContainSingle().Which.LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Removing_all_devices_counts_and_removes_only_the_subjects_own()
    {
        var subjectId = await SubjectAsync();
        var otherId = await SubjectAsync();
        await TrustAsync(subjectId);
        await TrustAsync(subjectId);
        var others = await TrustAsync(otherId);

        (await Devices().RemoveAllAsync(subjectId, Ct)).Should().Be(2);

        (await Devices().ListAsync(subjectId, Ct)).Should().BeEmpty();
        (await Devices().ListAsync(otherId, Ct)).Should().ContainSingle().Which.Id.Should().Be(others);
    }
}
