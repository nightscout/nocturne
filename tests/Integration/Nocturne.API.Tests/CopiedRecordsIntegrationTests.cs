using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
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
    private Task AsPersonAsync(TenantContext tenant, Func<IServiceProvider, Task> edit) => AsAsync(tenant, AuthType.SessionCookie, edit);

    private Task AsAsync(TenantContext tenant, AuthType authType, Func<IServiceProvider, Task> edit) => InScopeAsync(tenant, async services =>
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        actor.IsSystem = false;
        actor.SubjectId = Guid.CreateVersion7();
        actor.AuthType = authType.ToString();
        actor.TokenId = authType == AuthType.SessionCookie ? null : Guid.CreateVersion7();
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
            case TempBasal temp: (temp.Rate, temp.EndTimestamp) = (1 + (minutes / 1000), temp.StartTimestamp.AddMinutes(30)); break;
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

    [Fact]
    public Task Temp_basals() => FollowsAsync<TempBasal, ITempBasalRepository>(
        (p, r) => p.Treatments.PublishTempBasalsAsync(r, Source, WriteOrigin.Live, reconcile: false), t => t.Rate += 1);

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
        // An app's own write is no person's edit.
        await AsAsync(tenant, AuthType.DirectGrant, async services =>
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
            (await copied.GetChangedByPersonAsync<T>(Source, _t0, _t0.AddMinutes(400))).Should().Equal(
                new Dictionary<string, DateTime> { [edited] = _t0.AddMinutes(100), [deletedByPerson] = _t0.AddMinutes(300) });
            (await copied.GetChangedByPersonAsync<T>(Source, _t0, _t0.AddMinutes(299))).Keys.Should().Equal(edited);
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

    /// <summary>The remote says another value and time for each record: the person's value stays, the rest follows.</summary>
    [Fact]
    public async Task A_correction_leaves_the_field_a_person_edited()
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7().ToString())];
        CarbIntake[] Served(double more, double later) => [.. ids.Select((id, i) =>
        {
            var carbs = Record<CarbIntake>(id, (100 * i) + later);
            (carbs.Carbs, carbs.FatGrams) = (40 + more, 5 + more);
            return carbs;
        })];
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishCarbIntakesAsync(Served(0, 0), Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ICarbIntakeRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            stored.Carbs = 42;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            await repository.DeleteByLegacyIdAsync(ids[2], WriteOrigin.Live);
        });

        for (var i = 0; i < 2; i++)
            await InScopeAsync(tenant, async services =>
                (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(Served(5, 1), Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<ICarbIntakeRepository>().GetByLegacyIdsAsync(ids))
                .OrderBy(c => c.Timestamp).Select(c => (c.LegacyId, c.Carbs, c.FatGrams, c.Timestamp)).Should().Equal(
                    (ids[0], 45d, 10d, _t0.AddMinutes(1)), (ids[1], 42d, 10d, _t0.AddMinutes(101))));
    }

    /// <summary>A person saves an edit while the delete is under way, which waits for it and then leaves the record.</summary>
    [Fact]
    public async Task A_delete_that_meets_an_edit_being_saved_leaves_the_record()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));

        await using var connection = await OpenPostgresAsync();
        await using var edit = await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = edit;
            command.CommandText = "UPDATE boluses SET edited_fields = 'Insulin' WHERE legacy_id = @id AND tenant_id = @tenant";
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("tenant", tenant.TenantId);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var deleted = -1;
        var delete = InScopeAsync(tenant, async services =>
            deleted = await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<Bolus>(Source, [id]));
        await Task.WhenAny(delete, Task.Delay(TimeSpan.FromSeconds(1)));
        delete.IsCompleted.Should().BeFalse("the edit holds the row");
        await edit.CommitAsync();
        await delete;

        deleted.Should().Be(0);
    }

    /// <summary>A bolus calculation marks no edited field, so one that a person edited stays whole.</summary>
    [Fact]
    public async Task A_correction_leaves_a_bolus_calculation_a_person_edited()
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 2).Select(_ => Guid.CreateVersion7().ToString())];
        BolusCalculation[] Served(double carbs, double later) => [.. ids.Select((id, i) =>
        {
            var calculation = Record<BolusCalculation>(id, (100 * i) + later);
            calculation.CarbInput = carbs;
            return calculation;
        })];
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusCalculationsAsync(Served(12, 0), Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBolusCalculationRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            stored.CarbInput = 14;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(Served(10, 1), Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IBolusCalculationRepository>().GetByLegacyIdsAsync(ids))
                .OrderBy(c => c.Timestamp).Select(c => (c.CarbInput, c.Timestamp)).Should().Equal(
                    (10d, _t0.AddMinutes(1)), (14d, _t0.AddMinutes(100))));
    }

    /// <summary>
    /// An edit from before injections marked them has no mark, though a later one of another field has. One whose edits are
    /// all marked follows its source in the rest.
    /// </summary>
    [Theory]
    [InlineData("Units", 5)]
    [InlineData("Notes", 0)]
    [InlineData(null, 0)]
    public async Task A_correction_leaves_a_basal_injection_a_person_edited(string? marked, int movedBy)
    {
        var tenant = await NewTenantAsync();
        string id = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBasalInjectionsAsync([Record<BasalInjection>(id, 0), Record<BasalInjection>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBasalInjectionRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            stored.Units = 14;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.BasalInjections.Where(i => i.LegacyId == id).ExecuteUpdateAsync(i => i.SetProperty(e => e.EditedFields, marked == null ? null : new[] { marked }));

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(
                [Record<BasalInjection>(id, 5), Record<BasalInjection>(beside, 105)], Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
        {
            var stored = (await services.GetRequiredService<IBasalInjectionRepository>().GetByLegacyIdAsync(id))!;
            (stored.Units, stored.Timestamp).Should().Be((14, _t0.AddMinutes(movedBy)));
            (await services.GetRequiredService<IBasalInjectionRepository>().GetByLegacyIdAsync(beside))!.Timestamp.Should().Be(_t0.AddMinutes(105));
            (await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<BasalInjection>(Source, [id])).Should().Be(0);
        });
    }

    [Fact]
    public async Task A_correction_leaves_a_note_a_person_edited_before_notes_marked_it()
    {
        var tenant = await NewTenantAsync();
        string edited = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishNotesAsync([Record<Note>(edited, 0), Record<Note>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<INoteRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            stored.Text = "mine";
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.Notes.ExecuteUpdateAsync(n => n.SetProperty(e => e.EditedFields, (string[]?)null));

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(
                [Record<Note>(edited, 5), Record<Note>(beside, 105)], Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<INoteRepository>().GetByLegacyIdsAsync([edited, beside]))
                .OrderBy(n => n.Timestamp).Select(n => (n.Text, n.Timestamp)).Should().Equal(
                    ("mine", _t0), ($"note {beside}", _t0.AddMinutes(105))));
    }

    /// <summary>An edit from before temp basals marked them, still in the audit log or out of it: its rate and its time both stay.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_correction_and_a_delete_leave_a_temp_basal_a_person_edited_before_it_was_marked(bool logged)
    {
        var tenant = await NewTenantAsync();
        string edited = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(edited, 0), Record<TempBasal>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            stored.Rate = 0.5;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
        {
            await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.EditedFields, (string[]?)null));
            if (!logged)
            {
                await db.MutationAuditLog.ExecuteDeleteAsync();
                await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.SysCreatedAt, e => e.SysCreatedAt.AddDays(-100)));
                await db.TempBasals.Where(t => t.LegacyId == beside).ExecuteUpdateAsync(t => t.SetProperty(e => e.SysUpdatedAt, e => e.SysCreatedAt));
            }
        }

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([edited, beside, "unknown"], Source)).Should().Equal(edited);
            (await copied.CorrectAsync([Record<TempBasal>(edited, 5), Record<TempBasal>(beside, 105)], Source)).Should().BeTrue();
            (await copied.DeleteAsync<TempBasal>(Source, [edited])).Should().Be(0);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdsAsync([edited, beside]))
                .OrderBy(t => t.StartTimestamp).Select(t => (t.Rate, t.StartTimestamp)).Should().Equal(
                    (0.5, _t0), (1.105, _t0.AddMinutes(105))));
    }

    /// <summary>The remote ends the temp basal early: the rate stays the person's, and no insulin counts after the end.</summary>
    [Fact]
    public async Task A_temp_basal_whose_rate_a_person_marked_takes_the_end_of_its_source()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(id, 0)], Source, WriteOrigin.Live));
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.ScheduledRate, 0.8).SetProperty(e => e.ReportedPercent, 120));
        // The v4 edit sends the rate without the scheduled one, which clears it, and that is no edit.
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            (stored.Rate, stored.ScheduledRate) = (0.5, null);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        var ended = Record<TempBasal>(id, 0);
        ended.EndTimestamp = _t0.AddMinutes(10);

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([id], Source)).Should().BeEmpty();
            (await copied.CorrectAsync([ended], Source)).Should().BeTrue();
            var stored = (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdAsync(id))!;
            (stored.Rate, stored.EndTimestamp).Should().Be((0.5, _t0.AddMinutes(10)));
            (await copied.DeleteAsync<TempBasal>(Source, [id])).Should().Be(0);
        });
    }

    /// <summary>
    /// A pump that a sync copies, or that a person adds, is linked to the temp basals it explains, old ones too. That is no
    /// edit of them, so they still follow the remote.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_that_a_pump_was_linked_to_counts_as_nobodys_edit(bool byPerson)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(id, 0)], Source, WriteOrigin.Live));
        var pump = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
        {
            db.PatientDevices.Add(new PatientDeviceEntity { Id = pump, TenantId = tenant.TenantId });
            await db.SaveChangesAsync();
            if (!byPerson)
                await db.TempBasals.ExecuteUpdateAsync(t => t
                    .SetProperty(e => e.SysUpdatedAt, e => e.SysCreatedAt.AddDays(-100)).SetProperty(e => e.SysCreatedAt, e => e.SysCreatedAt.AddDays(-100)));
        }

        async Task LinkAsync(IServiceProvider services)
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            (await repository.SetPatientDeviceIdsAsync(new Dictionary<Guid, Guid> { [stored.Id] = pump })).Should().BePositive();
        }
        await (byPerson ? AsPersonAsync(tenant, LinkAsync) : InScopeAsync(tenant, LinkAsync));

        await InScopeAsync(tenant, async services =>
        {
            (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdAsync(id))!.PatientDeviceId.Should().Be(pump);
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([id], Source)).Should().BeEmpty();
            (await copied.GetNewestAsync<TempBasal>(Source, null, 1)).Should().ContainSingle().Which.EditedByPerson.Should().BeFalse();
            (await copied.DeleteAsync<TempBasal>(Source, [id])).Should().Be(1);
        });
    }

    [Fact]
    public async Task A_bolus_says_itself_what_a_person_edited_so_none_is_left_whole()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBolusRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            stored.Insulin = 2;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetLeftWholeAsync<Bolus>([id], Source)).Should().BeEmpty());
    }

    /// <summary>A mark outlives the log that recorded the edit.</summary>
    [Fact]
    public async Task A_note_with_a_mark_counts_as_edited_when_the_audit_log_no_longer_holds_the_edit()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishNotesAsync([Record<Note>(id, 0)], Source, WriteOrigin.Live));
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.Notes.ExecuteUpdateAsync(n => n.SetProperty(e => e.EditedFields, new[] { "Text" }));

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetNewestAsync<Note>(Source, null, 10)).Should().ContainSingle().Which.EditedByPerson.Should().BeTrue();
            (await copied.DeleteAsync<Note>(Source, [id])).Should().Be(0);
        });
    }

    /// <summary>Once the audit log is purged past it, nothing tells a person's edit without a mark from any other change.</summary>
    [Fact]
    public Task A_calculation_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<BolusCalculation, IBolusCalculationRepository>(
            (p, r) => p.Treatments.PublishBolusCalculationsAsync(r, Source, WriteOrigin.Live), c => c.CarbInput += 5);

    [Fact]
    public Task A_note_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<Note, INoteRepository>(
            (p, r) => p.Metadata.PublishNotesAsync(r, Source, WriteOrigin.Live), n => n.Text += " changed");

    [Fact]
    public Task A_basal_injection_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<BasalInjection, IBasalInjectionRepository>(
            (p, r) => p.Treatments.PublishBasalInjectionsAsync(r, Source, WriteOrigin.Live), i => i.Units += 1);

    private async Task CountsAsEditedOnceTheLogIsPurgedAsync<T, TRepository>(
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish, Action<T> change)
        where T : class, IV4Record, new()
        where TRepository : class, ILegacyKeyedRepository<T>
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 2).Select(_ => Guid.CreateVersion7().ToString())];
        await InScopeAsync(tenant, services => publish(
            services.GetRequiredService<IConnectorPublisher>(), [Record<T>(ids[0], 0), Record<T>(ids[1], 1)]));
        await InScopeAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            change(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);

            var purgedSince = DateTime.UtcNow.AddMinutes(1);
            (await repository.GetNewestCopiedAsync(Source, null, 10, purgedSince)).Select(r => r.EditedByPerson).Should().Equal(true, false);
            (await repository.GetNewestCopiedAsync(Source, null, 10, null)).Select(r => r.EditedByPerson).Should().Equal(false, false);
            (await repository.DeleteUneditedFromSourceAsync(Source, ids, purgedSince, WriteOrigin.Live)).Should().Be(1);
        });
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
