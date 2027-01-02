using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>Writes of the primary insulin that overlap, on PostgreSQL: one insulin holds the mark after them, never none.</summary>
[Trait("Category", "Integration")]
public class PatientInsulinPrimaryPostgresTests(PatientInsulinPrimaryPostgresTests.Database database)
    : IClassFixture<PatientInsulinPrimaryPostgresTests.Database>
{
    private const int Rounds = 40;

    public sealed class Database() : MigratedDatabase("primary_insulin_race");

    private PatientInsulinRepository Insulins(Guid tenant) => new(
        new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant)),
        NullLogger<PatientInsulinRepository>.Instance, TimeProvider.System);

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"ins-{tenant:N}", "primary-insulin-race");
        return tenant;
    }

    private static PatientInsulin Insulin(string name, Guid id = default) => new()
    {
        Id = id,
        Name = name,
        Role = InsulinRole.Bolus,
        IsPrimary = true,
        IsCurrent = true,
        InsulinCategory = InsulinCategory.RapidActing,
        Dia = 4.0,
        Peak = 75,
        Curve = "rapid-acting",
    };

    [Fact]
    public async Task Two_insulins_made_primary_at_once_leave_one_primary()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var tenant = await TenantAsync();
            var insulins = Insulins(tenant);
            var a = await insulins.CreateAsync(Insulin("Humalog"), WriteOrigin.Live);
            var b = await insulins.CreateAsync(Insulin("Fiasp"), WriteOrigin.Live);

            await Task.WhenAll(
                Task.Run(() => insulins.SetPrimaryAsync(a.Id)),
                Task.Run(() => insulins.SetPrimaryAsync(b.Id)));

            (await insulins.GetAllAsync()).Should().ContainSingle(i => i.IsPrimary, "round {0}", round);
        }
    }

    /// <summary>The sync reads that an own insulin is primary, and the person moves the mark to the copy meanwhile.</summary>
    [Fact]
    public async Task A_copy_made_primary_during_a_sync_stays_primary()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var insulins = Insulins(await TenantAsync());
            var sent = Insulin("Humalog", Guid.NewGuid());
            var copy = (await insulins.MirrorAsync([sent], [])).Rows.HeldCopyOf(sent.Id)!.Value;
            var own = await insulins.CreateAsync(Insulin("Fiasp"), WriteOrigin.Live);
            await insulins.SetPrimaryAsync(own.Id);

            await Task.WhenAll(
                Task.Run(() => insulins.MirrorAsync([sent], [sent.Id])),
                Task.Run(() => insulins.SetPrimaryAsync(copy)));

            (await insulins.GetAllAsync()).Should().ContainSingle(i => i.IsPrimary, "round {0}", round)
                .Which.Id.Should().Be(copy);
        }
    }
}
