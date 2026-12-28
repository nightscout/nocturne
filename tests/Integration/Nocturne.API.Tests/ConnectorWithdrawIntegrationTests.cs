using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The rows of records their source deleted go, but for those a person edited and those of another source or tenant, and
/// the source can store them again.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ConnectorWithdrawIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.GlookoConnector;
    private const string Other = DataSources.TidepoolConnector;

    private readonly DateTime _t0 = RecordTime.AtMillisecond(DateTime.UtcNow.AddDays(-2));

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "withdraw-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Withdraw"), slug, "Withdraw", true, false);
    }

    private async Task InScopeAsync(TenantContext tenant, Func<IServiceProvider, Task> act)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:withdraw");
        await act(scope.ServiceProvider);
    }

    private Task PublisherAsync(TenantContext tenant, Func<IConnectorPublisher, Task> act) =>
        InScopeAsync(tenant, services => act(services.GetRequiredService<IConnectorPublisher>()));

    /// <summary>Runs <paramref name="edit"/> as a signed-in person's write.</summary>
    private Task AsPersonAsync(TenantContext tenant, Func<IServiceProvider, Task> edit) => InScopeAsync(tenant, async services =>
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        actor.IsSystem = false;
        actor.SubjectId = Guid.CreateVersion7();
        actor.AuthType = AuthType.SessionCookie.ToString();
        await edit(services);
    });

    private T Record<T>(string id, double minutes, string source) where T : class, IV4Record, new()
    {
        var record = new T { LegacyId = id, Timestamp = _t0.AddMinutes(minutes), DataSource = source, Device = source };
        switch (record)
        {
            case BGCheck check: (check.Glucose, check.Units) = (100, GlucoseUnit.MgDl); break;
            case Note note: (note.Text, note.SyncIdentifier) = ("note", id); break;
            case DeviceEvent change: (change.EventType, change.SyncIdentifier) = (DeviceEventType.SiteChange, id); break;
        }

        return record;
    }

    [Fact]
    public Task Blood_glucose_checks() => TreatmentsAsync<BGCheck, IBGCheckRepository>(
        SyncDataType.ManualBG, (p, r, source) => p.Treatments.PublishBGChecksAsync(r, source, WriteOrigin.Live), c => c.Glucose += 5);

    [Fact]
    public Task Notes() => TreatmentsAsync<Note, INoteRepository>(
        SyncDataType.Notes, (p, r, source) => p.Metadata.PublishNotesAsync(r, source, WriteOrigin.Live), n => n.Text += " changed");

    [Fact]
    public Task Device_events() => TreatmentsAsync<DeviceEvent, IDeviceEventRepository>(
        SyncDataType.DeviceEvents, (p, r, source) => p.Device.PublishDeviceEventsAsync(r, source, WriteOrigin.Live), e => e.Notes = "changed");

    private async Task TreatmentsAsync<T, TRepository>(
        SyncDataType type, Func<IConnectorPublisher, IEnumerable<T>, string, Task<bool>> publish, Action<T> edit)
        where T : class, IV4Record, new()
        where TRepository : class, ILegacyKeyedRepository<T>
    {
        var (tenant, elsewhere) = (await NewTenantAsync(), await NewTenantAsync());
        string[] all = ["plain", "edited", "others", "kept"];
        Task PublishAsync(TenantContext to) => PublisherAsync(to, async publisher =>
        {
            (await publish(publisher, [Record<T>("plain", 0, Source), Record<T>("edited", 100, Source), Record<T>("kept", 200, Source)], Source)).Should().BeTrue();
            (await publish(publisher, [Record<T>("others", 300, Other)], Other)).Should().BeTrue();
        });
        await PublishAsync(tenant);
        await PublishAsync(elsewhere);
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync("edited"))!;
            edit(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await PublisherAsync(tenant, async publisher =>
            (await publisher.Treatments.WithdrawTreatmentsAsync(type, Source, new HashSet<string> { "plain", "edited", "others" })).Should().Be(1));

        await LiveAsync(tenant, "edited", "kept", "others");
        await LiveAsync(elsewhere, all);
        await PublishAsync(tenant);
        await LiveAsync(tenant, all);

        Task LiveAsync(TenantContext of, params string[] ids) => InScopeAsync(of, async services =>
            (await services.GetRequiredService<TRepository>().GetByLegacyIdsAsync(all)).Select(r => r.LegacyId).Should().BeEquivalentTo(ids));
    }

    [Fact]
    public async Task The_suspension_of_a_deleted_suspend_goes_with_it()
    {
        var tenant = await NewTenantAsync();
        var suspend = Record<DeviceEvent>("suspend", 0, Source);
        suspend.EventType = DeviceEventType.PumpSuspend;
        await PublisherAsync(tenant, async publisher =>
            (await publisher.Device.PublishDeviceEventsAsync([suspend], Source, WriteOrigin.Live)).Should().BeTrue());
        await SuspensionsAsync(1);

        await PublisherAsync(tenant, async publisher =>
            (await publisher.Treatments.WithdrawTreatmentsAsync(SyncDataType.DeviceEvents, Source, new HashSet<string> { "suspend" })).Should().Be(1));

        await SuspensionsAsync(0);

        Task SuspensionsAsync(int count) => InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IStateSpanRepository>().GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Should().HaveCount(count));
    }

    /// <summary>The other source reports the span itself, so nothing would store it again.</summary>
    [Theory]
    [InlineData(true, "suspend")]
    [InlineData(true, "suspend", "resume")]
    [InlineData(true, "resume")]
    [InlineData(false, "suspend")]
    [InlineData(false, "suspend", "resume")]
    public async Task A_suspension_that_a_person_edited_or_another_source_reports_outlives_its_events(
        bool edited, params string[] withdrawn)
    {
        var tenant = await NewTenantAsync();
        var suspend = Record<DeviceEvent>("suspend", 0, Source);
        var resume = Record<DeviceEvent>("resume", 30, Source);
        (suspend.EventType, resume.EventType) = (DeviceEventType.PumpSuspend, DeviceEventType.PumpResume);
        await PublisherAsync(tenant, async publisher =>
        {
            (await publisher.Device.PublishDeviceEventsAsync([suspend, resume], Source, WriteOrigin.Live)).Should().BeTrue();
            if (!edited)
                (await publisher.Metadata.PublishStateSpansAsync(
                    [
                        new StateSpan
                        {
                            OriginalId = "reported", Category = StateSpanCategory.PumpMode, State = nameof(PumpModeState.Suspended),
                            StartTimestamp = _t0, EndTimestamp = _t0.AddMinutes(30), Source = Other,
                        },
                    ], Other, WriteOrigin.Live)).Should().BeTrue();
        });
        if (edited)
            await AsPersonAsync(tenant, async services =>
            {
                var spans = services.GetRequiredService<IStateSpanRepository>();
                var span = (await spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
                span.StartTimestamp = _t0.AddMinutes(5);
                (await spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
            });

        await PublisherAsync(tenant, async publisher =>
            (await publisher.Treatments.WithdrawTreatmentsAsync(SyncDataType.DeviceEvents, Source, withdrawn.ToHashSet())).Should().Be(withdrawn.Length));

        await InScopeAsync(tenant, async services =>
        {
            var left = (await services.GetRequiredService<IStateSpanRepository>().GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Should().ContainSingle().Subject;
            (left.Source, left.StartTimestamp, left.EndTimestamp).Should()
                .Be((edited ? Source : Other, _t0.AddMinutes(edited ? 5 : 0), _t0.AddMinutes(30)));
        });
    }

    [Fact]
    public async Task A_suspension_no_one_edited_is_open_again_when_its_resume_is_withdrawn()
    {
        var tenant = await NewTenantAsync();
        var suspend = Record<DeviceEvent>("suspend", 0, Source);
        var resume = Record<DeviceEvent>("resume", 30, Source);
        (suspend.EventType, resume.EventType) = (DeviceEventType.PumpSuspend, DeviceEventType.PumpResume);
        await PublisherAsync(tenant, async publisher =>
        {
            (await publisher.Device.PublishDeviceEventsAsync([suspend, resume], Source, WriteOrigin.Live)).Should().BeTrue();
            (await publisher.Treatments.WithdrawTreatmentsAsync(SyncDataType.DeviceEvents, Source, new HashSet<string> { "resume" })).Should().Be(1);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IStateSpanRepository>().GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Should().ContainSingle().Which.EndTimestamp.Should().BeNull());
    }

    /// <summary>Two sources report one exercise: the copy that stays is the one reads then serve.</summary>
    [Fact]
    public async Task Another_sources_copy_of_a_withdrawn_activity_takes_its_place()
    {
        var tenant = await NewTenantAsync();
        await PublisherAsync(tenant, async publisher =>
        {
            (await publisher.Metadata.PublishActivityAsync([Exercise("plain", 0)], Source, WriteOrigin.Live)).Should().BeTrue();
            (await publisher.Metadata.PublishActivityAsync([Exercise("copy", 0)], Other, WriteOrigin.Live)).Should().BeTrue();
        });
        await ServedAsync("plain");

        await PublisherAsync(tenant, async publisher =>
            (await publisher.Metadata.WithdrawActivitiesAsync(Source, Withdrawn)).Should().Be(1));

        await ServedAsync("copy");

        Task ServedAsync(string id) => InScopeAsync(tenant, async services =>
        {
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            (await db.StateSpans.Where(s => !s.IsDuplicate).Select(s => s.LegacyId).ToListAsync()).Should().Equal(id);
        });
    }

    private Activity Exercise(string id, double minutes) => new()
    {
        Id = id,
        Type = "exercise",
        Name = "Run",
        Duration = 30,
        EnteredBy = Source,
        Mills = new DateTimeOffset(_t0.AddMinutes(minutes)).ToUnixTimeMilliseconds(),
    };

    private Task PublishExercisesAsync(TenantContext tenant) => PublisherAsync(tenant, async publisher =>
    {
        (await publisher.Metadata.PublishActivityAsync([Exercise("plain", 0), Exercise("edited", 100), Exercise("kept", 200)], Source, WriteOrigin.Live)).Should().BeTrue();
        (await publisher.Metadata.PublishActivityAsync([Exercise("others", 300)], Other, WriteOrigin.Live)).Should().BeTrue();
    });

    private Task EditExerciseAsync(TenantContext tenant, string id) => AsPersonAsync(tenant, async services =>
    {
        var changed = Exercise(id, 100);
        changed.Duration = 45;
        (await services.GetRequiredService<IActivityService>().UpdateActivityAsync(id, changed, WriteOrigin.Live)).Should().NotBeNull();
    });

    private Task ExercisesAsync(TenantContext tenant, params string[] ids) => InScopeAsync(tenant, async services =>
    {
        await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        (await db.StateSpans.Select(s => s.LegacyId).ToListAsync()).Should().BeEquivalentTo(ids);
    });

    private static readonly HashSet<string> Withdrawn = ["plain", "edited", "others"];

    [Fact]
    public async Task Activities()
    {
        var (tenant, elsewhere) = (await NewTenantAsync(), await NewTenantAsync());
        await PublishExercisesAsync(tenant);
        await PublishExercisesAsync(elsewhere);
        await EditExerciseAsync(tenant, "edited");

        await PublisherAsync(tenant, async publisher =>
        {
            (await publisher.Metadata.WithdrawActivitiesAsync(Source, new HashSet<string>())).Should().Be(0);
            (await publisher.Metadata.WithdrawActivitiesAsync(Source, Withdrawn)).Should().Be(1);
            (await publisher.Metadata.WithdrawActivitiesAsync(Source, Withdrawn)).Should().Be(0);
        });

        await ExercisesAsync(tenant, "edited", "kept", "others");
        await ExercisesAsync(elsewhere, "plain", "edited", "kept", "others");
        await PublishExercisesAsync(tenant);
        await ExercisesAsync(tenant, "plain", "edited", "kept", "others");
    }

    /// <summary>Once the audit log is purged past it, nothing tells a person's edit from any other change.</summary>
    [Fact]
    public async Task An_activity_changed_before_what_the_audit_log_still_holds_counts_as_edited()
    {
        var tenant = await NewTenantAsync();
        await PublishExercisesAsync(tenant);
        await PublisherAsync(tenant, async publisher =>
        {
            var changed = Exercise("edited", 100);
            changed.Duration = 45;
            (await publisher.Metadata.PublishActivityAsync([changed], Source, WriteOrigin.Live)).Should().BeTrue();
        });

        await InScopeAsync(tenant, async services =>
        {
            var keys = services.GetRequiredService<IDecomposedActivityKeys>();
            (await keys.WithdrawUneditedSpansAsync(Source, Withdrawn, DateTime.UtcNow.AddMinutes(1))).Should().Equal("plain");
            (await keys.WithdrawUneditedSpansAsync(Source, Withdrawn, null)).Should().Equal("edited");
        });
    }

    /// <summary>A person saves an edit while the withdrawal is under way, which waits for it and then leaves the activity.</summary>
    [Fact]
    public async Task A_withdrawal_that_meets_an_edit_being_saved_leaves_the_activity()
    {
        var tenant = await NewTenantAsync();
        await PublishExercisesAsync(tenant);
        await using var connection = await OpenPostgresAsync();
        await using var edit = await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = edit;
            command.CommandText = """
                UPDATE state_spans SET updated_at = updated_at WHERE original_id = 'plain' AND tenant_id = @tenant;
                INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, actor_subject_id, auth_type, created_at)
                SELECT gen_random_uuid(), tenant_id, 'StateSpan', id, 'update', gen_random_uuid(), 'SessionCookie', now()
                FROM state_spans WHERE original_id = 'plain' AND tenant_id = @tenant
                """;
            command.Parameters.AddWithValue("tenant", tenant.TenantId);
            (await command.ExecuteNonQueryAsync()).Should().Be(2);
        }

        var deleted = -1;
        var withdrawal = PublisherAsync(tenant, async publisher =>
            deleted = await publisher.Metadata.WithdrawActivitiesAsync(Source, new HashSet<string> { "plain" }));
        await Task.WhenAny(withdrawal, Task.Delay(TimeSpan.FromSeconds(1)));
        withdrawal.IsCompleted.Should().BeFalse("the edit holds the row");
        await edit.CommitAsync();
        await withdrawal;

        deleted.Should().Be(0);
    }

    [Fact]
    public Task Body_weights() => SamplesAsync(
        (id, source) => new BodyWeight { Id = id, Mills = new DateTimeOffset(_t0).ToUnixTimeMilliseconds(), WeightKg = 70, DataSource = source },
        (p, r, source) => p.Metadata.PublishBodyWeightsAsync(r, source, WriteOrigin.Live),
        (p, ids) => p.Metadata.WithdrawBodyWeightsAsync(Source, ids), db => db.BodyWeights.Select(r => r.Id));

    [Fact]
    public Task Step_counts() => SamplesAsync(
        (id, source) => new StepCount { Id = id, Timestamp = _t0, Metric = 4000, Source = 1, DataSource = source },
        (p, r, source) => p.Metadata.PublishStepCountsAsync(r, source, WriteOrigin.Live),
        (p, ids) => p.Metadata.WithdrawStepCountsAsync(Source, ids), db => db.StepCounts.Select(r => r.Id));

    [Fact]
    public Task Heart_rates() => SamplesAsync(
        (id, source) => new HeartRate { Id = id, Timestamp = _t0, Bpm = 61, DataSource = source },
        (p, r, source) => p.Metadata.PublishHeartRatesAsync(r, source, WriteOrigin.Live),
        (p, ids) => p.Metadata.WithdrawHeartRatesAsync(Source, ids), db => db.HeartRates.Select(r => r.Id));

    private async Task SamplesAsync<T>(
        Func<string, string, T> sample, Func<IConnectorPublisher, IEnumerable<T>, string, Task<bool>> publish,
        Func<IConnectorPublisher, IReadOnlySet<string>, Task<int>> withdraw, Func<NocturneDbContext, IQueryable<Guid>> live)
    {
        var tenant = await NewTenantAsync();
        Guid[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7())];
        var (gone, others, kept) = (ids[0], ids[1], ids[2]);
        Task PublishAsync() => PublisherAsync(tenant, async publisher =>
        {
            (await publish(publisher, [sample($"{gone}", Source), sample($"{kept}", Source)], Source)).Should().BeTrue();
            (await publish(publisher, [sample($"{others}", Other)], Other)).Should().BeTrue();
        });
        await PublishAsync();

        await PublisherAsync(tenant, async publisher =>
            (await withdraw(publisher, new HashSet<string> { $"{gone}", $"{others}" })).Should().Be(1));

        await LiveAsync(others, kept);
        await PublishAsync();
        await LiveAsync(ids);

        Task LiveAsync(params Guid[] expected) => InScopeAsync(tenant, async services =>
        {
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            (await live(db).ToListAsync()).Should().BeEquivalentTo(expected);
        });
    }

    [Fact]
    public async Task System_events()
    {
        var (tenant, elsewhere) = (await NewTenantAsync(), await NewTenantAsync());
        SystemEvent Alarm(string id, string source) => new()
        {
            OriginalId = id,
            Source = source,
            EventType = SystemEventType.Alarm,
            Category = SystemEventCategory.Pump,
            Mills = new DateTimeOffset(_t0).ToUnixTimeMilliseconds(),
        };
        foreach (var to in new[] { tenant, elsewhere })
            await PublisherAsync(to, async publisher => (await publisher.Metadata.PublishSystemEventsAsync(
                [Alarm("plain", Source), Alarm("kept", Source), Alarm("others", Other)], Source, WriteOrigin.Live)).Should().BeTrue());

        await PublisherAsync(tenant, async publisher =>
        {
            (await publisher.Metadata.WithdrawSystemEventsAsync(Source, new HashSet<string>())).Should().Be(0);
            (await publisher.Metadata.WithdrawSystemEventsAsync(Source, new HashSet<string> { "plain", "others" })).Should().Be(1);
        });

        await LiveAsync(tenant, "kept", "others");
        await LiveAsync(elsewhere, "plain", "kept", "others");

        Task LiveAsync(TenantContext of, params string[] ids) => InScopeAsync(of, async services =>
            (await services.GetRequiredService<ISystemEventRepository>().GetSystemEventsAsync()).Select(e => e.OriginalId).Should().BeEquivalentTo(ids));
    }
}
