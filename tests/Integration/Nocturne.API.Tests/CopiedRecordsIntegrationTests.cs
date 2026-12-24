using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What a connector reads of the records it copied, and what its delete of them takes: its own live records that no
/// person edited, for every record type whose deletes it follows.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class CopiedRecordsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.NocturneRemoteConnector;

    private readonly DateTime _t0 = RecordTime.AtMillisecond(DateTime.UtcNow.AddDays(-2));

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "copied-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Copied"), slug, "Copied", true, false);
    }

    private async Task InScopeAsync(TenantContext tenant, Func<IServiceProvider, Task> act)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:copied");
        await act(scope.ServiceProvider);
    }

    /// <summary>Runs <paramref name="edit"/> as a signed-in person's write.</summary>
    private Task AsPersonAsync(TenantContext tenant, Func<IServiceProvider, Task> edit) => InScopeAsync(tenant, async services =>
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        actor.IsSystem = false;
        actor.SubjectId = Guid.CreateVersion7();
        actor.AuthType = nameof(AuthType.SessionCookie);
        await edit(services);
    });

    private T Record<T>(string id, double minutes, string source = Source) where T : class, IV4Record, new()
    {
        var record = new T { LegacyId = id, Timestamp = _t0.AddMinutes(minutes), DataSource = source, Device = source };
        switch (record)
        {
            case Bolus bolus: bolus.Insulin = 1 + (minutes / 1000); break;
            case CarbIntake carbs: carbs.Carbs = 10 + minutes; break;
            case BGCheck check: (check.Glucose, check.Units) = (100 + minutes, GlucoseUnit.MgDl); break;
            case BasalInjection injection: injection.Units = 10 + (minutes / 100); break;
            case BolusCalculation calculation: calculation.CarbInput = 10 + minutes; break;
            case SensorGlucose glucose: glucose.Mgdl = 100 + minutes; break;
            case Note note: note.Text = $"note {id}"; break;
            case DeviceEvent change: change.EventType = DeviceEventType.SiteChange; break;
        }

        return record;
    }

    [Fact]
    public Task Sensor_glucose() => FollowsAsync<SensorGlucose, ISensorGlucoseRepository>(
        (p, r) => p.Glucose.PublishSensorGlucoseAsync(r, Source, WriteOrigin.Live), g => g.Mgdl += 5);

    [Fact]
    public Task Boluses() => FollowsAsync<Bolus, IBolusRepository>(
        (p, r) => p.Treatments.PublishBolusesAsync(r, Source, WriteOrigin.Live), b => b.Insulin += 1);

    [Fact]
    public Task Carb_intakes() => FollowsAsync<CarbIntake, ICarbIntakeRepository>(
        (p, r) => p.Treatments.PublishCarbIntakesAsync(r, Source, WriteOrigin.Live), c => c.Carbs += 5);

    [Fact]
    public Task Blood_glucose_checks() => FollowsAsync<BGCheck, IBGCheckRepository>(
        (p, r) => p.Treatments.PublishBGChecksAsync(r, Source, WriteOrigin.Live), c => c.Glucose += 5);

    [Fact]
    public Task Basal_injections() => FollowsAsync<BasalInjection, IBasalInjectionRepository>(
        (p, r) => p.Treatments.PublishBasalInjectionsAsync(r, Source, WriteOrigin.Live), i => i.Units += 1);

    [Fact]
    public Task Bolus_calculations() => FollowsAsync<BolusCalculation, IBolusCalculationRepository>(
        (p, r) => p.Treatments.PublishBolusCalculationsAsync(r, Source, WriteOrigin.Live), c => c.CarbInput += 5);

    [Fact]
    public Task Notes() => FollowsAsync<Note, INoteRepository>(
        (p, r) => p.Metadata.PublishNotesAsync(r, Source, WriteOrigin.Live), n => n.Text += " changed");

    [Fact]
    public Task Device_events() => FollowsAsync<DeviceEvent, IDeviceEventRepository>(
        (p, r) => p.Device.PublishDeviceEventsAsync(r, Source, WriteOrigin.Live), e => e.Notes = "changed");

    private async Task FollowsAsync<T, TRepository>(
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish, Action<T> edit)
        where T : class, IV4Record, new()
        where TRepository : class, ILegacyKeyedRepository<T>
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7().ToString())];
        var (plain, edited, rewritten, deletedByPerson, reappearing) = (ids[0], ids[1], ids[2], ids[3], ids[4]);
        Task PublishAsync(params string[] sent) => InScopeAsync(tenant, async services =>
            (await publish(
                services.GetRequiredService<IConnectorPublisher>(),
                sent.Select(id => Record<T>(id, 100 * Array.IndexOf(ids, id))).ToList())).Should().BeTrue());

        await PublishAsync(ids);
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            edit(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            await repository.DeleteByLegacyIdAsync(deletedByPerson, WriteOrigin.Live);
        });
        // The connector's own write is no person's edit.
        await InScopeAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(rewritten))!;
            edit(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;

            (await copied.GetNewestAsync<T>(Source, null, 10)).Should().Equal(
                new CopiedRecord(reappearing, _t0.AddMinutes(400), false),
                new CopiedRecord(rewritten, _t0.AddMinutes(200), false),
                new CopiedRecord(edited, _t0.AddMinutes(100), true),
                new CopiedRecord(plain, _t0, false));
            (await copied.GetNewestAsync<T>(Source, _t0.AddMinutes(200), 2)).Select(r => r.LegacyId).Should().Equal(rewritten, edited);
            (await copied.GetNewestAsync<T>("another-source", null, 10)).Should().BeEmpty();
            var held = await copied.GetHeldAsync<T>([.. ids, "unknown"]);
            held.Held.Should().BeEquivalentTo(ids);

            (await copied.DeleteAsync<T>("another-source", ids)).Should().Be(0);
            (await copied.DeleteAsync<T>(Source, ids)).Should().Be(3);
            (await copied.GetNewestAsync<T>(Source, null, 10)).Select(r => r.LegacyId).Should().Equal(edited);
        });

        await PublishAsync(reappearing, deletedByPerson);

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetNewestAsync<T>(Source, null, 10))
                .Select(r => r.LegacyId).Should().Equal(reappearing, edited));
    }

    /// <summary>A loop would go on withholding basal for a suspend that the remote no longer has.</summary>
    [Fact]
    public async Task A_deleted_suspend_takes_the_suspension_it_opened()
    {
        var tenant = await NewTenantAsync();
        var suspend = Record<DeviceEvent>(Guid.CreateVersion7().ToString(), 0);
        suspend.EventType = DeviceEventType.PumpSuspend;
        async Task<int> SuspensionsAsync()
        {
            var count = 0;
            await InScopeAsync(tenant, async services => count = (await services.GetRequiredService<IStateSpanRepository>()
                .GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Count());
            return count;
        }

        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Device
            .PublishDeviceEventsAsync([suspend], Source, WriteOrigin.Live));
        (await SuspensionsAsync()).Should().Be(1);

        await InScopeAsync(tenant, async services => (await services.GetRequiredService<IConnectorPublisher>().Copied
            .DeleteAsync<DeviceEvent>(Source, [suspend.LegacyId!])).Should().Be(1));

        (await SuspensionsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task One_tenants_delete_leaves_anothers_copy_of_the_same_record()
    {
        var (mine, other) = (await NewTenantAsync(), await NewTenantAsync());
        var id = Guid.CreateVersion7().ToString();
        foreach (var tenant in new[] { mine, other })
            await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));

        await InScopeAsync(mine, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<Bolus>(Source, [id])).Should().Be(1));

        await InScopeAsync(other, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetNewestAsync<Bolus>(Source, null, 10)).Should().ContainSingle());
    }
}
