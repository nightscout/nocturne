// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (folder Repositories)
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>The primary bolus insulin gives insulin on board its action time, so a current one must not lose the mark by accident.</summary>
[Trait("Category", "Integration")]
public class Schema_PrimaryInsulinRace(Schema_PrimaryInsulinRace.Database database)
    : IClassFixture<Schema_PrimaryInsulinRace.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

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

    private static PatientInsulin Insulin(string name, InsulinRole role) => new()
    {
        Name = name, Role = role, IsPrimary = true, IsCurrent = true,
        InsulinCategory = InsulinCategory.RapidActing, Dia = 4.0, Peak = 75, Curve = "rapid-acting",
    };

    [Fact]
    public async Task Two_insulins_made_primary_at_once_leave_one_primary()
    {
        // Each round is the second half of two POST insulins that each stored a primary row: the two reads overlap.
        for (var round = 0; round < 40; round++)
        {
            var tenant = await TenantAsync();
            var insulins = Insulins(tenant);
            var a = await insulins.CreateAsync(Insulin("Humalog", InsulinRole.Bolus), WriteOrigin.Live, Ct);
            var b = await insulins.CreateAsync(Insulin("Fiasp", InsulinRole.Bolus), WriteOrigin.Live, Ct);

            await Task.WhenAll(
                Task.Run(() => Insulins(tenant).SetPrimaryAsync(a.Id, Ct)),
                Task.Run(() => Insulins(tenant).SetPrimaryAsync(b.Id, Ct)));

            (await insulins.GetAllAsync(Ct)).Count(i => i.IsPrimary)
                .Should().Be(1, "round {0}: each call cleared the other's mark", round);
        }
    }

    [Fact]
    public async Task A_primary_basal_insulin_does_not_take_the_bolus_primary_from_an_insulin_used_for_both()
    {
        var insulins = Insulins(await TenantAsync());
        var both = await insulins.CreateAsync(Insulin("Humalog", InsulinRole.Both), WriteOrigin.Live, Ct);
        await insulins.SetPrimaryAsync(both.Id, Ct);

        var basal = await insulins.CreateAsync(Insulin("Lantus", InsulinRole.Basal), WriteOrigin.Live, Ct);
        await insulins.SetPrimaryAsync(basal.Id, Ct);

        Guid? found = (await insulins.GetPrimaryBolusInsulinAsync(Ct))?.Id; found
            .Should().Be(both.Id, "the only current bolus insulin gives insulin on board its action time");
    }
}
