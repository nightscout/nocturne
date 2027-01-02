// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (folder Repositories)
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Two first API tokens of a site made at once, on PostgreSQL as the runtime role: the site must get one holder.
/// </summary>
[Trait("Category", "Integration")]
public class Identity_DeviceSubjectRace(Identity_DeviceSubjectRace.Database database)
    : IClassFixture<Identity_DeviceSubjectRace.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("device_subject_race");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private SubjectRepository Subjects(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant)), AccountLinkRoutes.Off, time: TimeProvider.System);

    [Fact]
    public async Task Two_first_tokens_made_at_once_share_one_holder_and_both_can_be_listed()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"race-{tenant:N}", "device-subject-race");

        // The first request has made the holder and has not committed yet.
        await using var first = Context(tenant);
        await using var open = await first.Database.BeginTransactionAsync(Ct);
        var firstHolder = await first.DeviceSubjectOf(tenant, Ct);

        // The second runs beside it. It may wait for the first (the fix) or finish at once (the defect).
        var second = Task.Run(() => Subjects(tenant).EnsureDeviceSubjectAsync(Ct));
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(3)));
        await open.CommitAsync(Ct);
        var secondHolder = await second;

        secondHolder.Should().Be(firstHolder, "a token issued to another holder is never listed and cannot be revoked");
        await using var db = Context(tenant);
        (await db.TenantMembers.CountAsync(
                m => m.TenantId == tenant
                    && m.Subject!.IsSystemSubject
                    && m.Subject.Name == DeviceSubjectFilter.DeviceSubjectName, Ct))
            .Should().Be(1);
    }
}
