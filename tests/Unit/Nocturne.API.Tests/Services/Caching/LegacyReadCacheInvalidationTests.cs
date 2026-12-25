using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Events;
using Nocturne.API.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Caching;

/// <summary>
/// The legacy read families are cleared from the repositories, whatever wrote through them, so the
/// contract is pinned over the repositories and the map, not over any caller.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyReadCacheInvalidationTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly NocturneDbContext _context;
    private readonly RecordingLegacyReads _written = new();

    public LegacyReadCacheInvalidationTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext($"legacy_read_cache_{Guid.NewGuid()}");
        _context.TenantId = Tenant;
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private static readonly Type[] GlucoseModels = [typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration)];

    private static readonly Type[] ProfileScopedModels =
        [typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule), typeof(SensitivitySchedule), typeof(TargetRangeSchedule)];

    private static IEnumerable<Type> TreatmentModels =>
        LegacyTreatmentTables.All.Select(t => t.Model)
            .Append(typeof(TreatmentFood)).Append(typeof(Nocturne.Core.Models.Food)).Append(typeof(SitePlacement)).Distinct();

    public static TheoryData<Type> RepositoryModels()
    {
        var data = new TheoryData<Type>();
        foreach (var model in TreatmentModels.Concat(GlucoseModels)
                     .Where(m => m != typeof(StateSpan) && m != typeof(TreatmentFood) && m != typeof(Nocturne.Core.Models.Food)
                         && m != typeof(SitePlacement)))
            data.Add(model);
        return data;
    }

    [Fact]
    public void Every_registry_table_but_the_activation_and_the_food_breakdown_map_to_treatments_only()
    {
        foreach (var model in TreatmentModels.Where(m => m != typeof(ProfileActivation)))
            LegacyReadCacheInvalidation.FamiliesByModel[model].Should().Equal([TenantCacheFamily.Treatments], model.Name);
    }

    [Fact]
    public void Every_glucose_table_maps_to_entries_only()
    {
        foreach (var model in GlucoseModels)
            LegacyReadCacheInvalidation.FamiliesByModel[model].Should().Equal([TenantCacheFamily.Entries], model.Name);
    }

    [Fact]
    public void Every_profile_scoped_model_maps_to_profile_versions_and_the_families_made_from_them()
    {
        foreach (var model in ProfileScopedModels)
            LegacyReadCacheInvalidation.FamiliesByModel[model].Should().BeEquivalentTo(
                [TenantCacheFamily.ProfileVersions, TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped], model.Name);
    }

    [Fact]
    public void A_profile_activation_maps_to_treatments_profile_activations_and_the_families_made_from_them()
    {
        LegacyReadCacheInvalidation.FamiliesByModel[typeof(ProfileActivation)]
            .Should().BeEquivalentTo(
                [TenantCacheFamily.Treatments, TenantCacheFamily.ProfileActivations, TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped]);
    }

    [Fact]
    public void A_patient_record_maps_to_the_patient_record_family_and_the_families_made_from_it()
    {
        LegacyReadCacheInvalidation.FamiliesByModel[typeof(PatientRecord)]
            .Should().BeEquivalentTo([TenantCacheFamily.PatientRecord, TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped]);
    }

    public static TheoryData<string, Type[]> ScheduleWrites()
    {
        var data = new TheoryData<string, Type[]>();
        foreach (var family in new[] { TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped })
        {
            data.Add(family, [typeof(BasalSchedule)]);
            data.Add(family, [typeof(ProfileActivation)]);
            data.Add(family, [typeof(PatientRecord)]);
            data.Add(family, [typeof(BasalSchedule), typeof(ProfileActivation), typeof(PatientRecord), typeof(Bolus)]);
        }
        return data;
    }

    /// <summary>
    /// A reader that makes a value of the schedule after any one clear makes it from the families not yet cleared, so
    /// none made before the last of those may stay.
    /// </summary>
    [Theory]
    [MemberData(nameof(ScheduleWrites))]
    public async Task A_value_made_between_two_clears_does_not_hold_the_old_schedule(string made, Type[] written)
    {
        string[] sources = [TenantCacheFamily.ProfileVersions, TenantCacheFamily.ProfileActivations, TenantCacheFamily.PatientRecord];
        var old = written.SelectMany(model => LegacyReadCacheInvalidation.FamiliesByModel[model]).Intersect(sources).ToHashSet();
        old.Should().NotBeEmpty();
        var madeIsOld = true;
        var cache = new Mock<ITenantCache>();
        cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string family, CancellationToken _) =>
            {
                old.Remove(family);
                if (family == made)
                    madeIsOld = false;
                madeIsOld |= old.Count > 0;
                return Task.CompletedTask;
            });

        await new LegacyReadCacheInvalidation(cache.Object, NullLogger<LegacyReadCacheInvalidation>.Instance).WrittenAsync(written);

        madeIsOld.Should().BeFalse();
    }

    [Fact]
    public void Nothing_else_maps_to_a_family()
    {
        LegacyReadCacheInvalidation.FamiliesByModel.Keys
            .Should().BeEquivalentTo(
                TreatmentModels.Concat(GlucoseModels).Concat(ProfileScopedModels).Append(typeof(PatientRecord)));
    }

    /// <summary>
    /// Every repository takes the port as optional, so without the API's registration every write would
    /// clear nothing and every other test here would still pass.
    /// </summary>
    [Fact]
    public async Task The_api_registrations_give_a_repository_the_port_that_clears_the_cache()
    {
        var services = new ServiceCollection().AddDomainServices().AddV4Infrastructure();
        Nocturne.Infrastructure.Data.Extensions.ServiceCollectionExtensions.AddV4Repositories(services);
        services.Should().ContainSingle(d => d.ServiceType == typeof(ILegacyReadCacheInvalidation))
            .Which.ImplementationType.Should().Be<LegacyReadCacheInvalidation>();
        Nocturne.Infrastructure.Data.Extensions.ServiceCollectionExtensions.AddDataServices(new ServiceCollection())
            .Should().ContainSingle(d => d.ServiceType == typeof(IRecordChangePublisher))
            .Which.ImplementationType.Should().Be<RecordChangePublisher>();

        var cache = new Mock<ITenantCache>();
        services
            .AddLogging()
            .AddSingleton<INocturneDbContextFactory>(new TestNocturneDbContextFactory(_context))
            .AddSingleton(Mock.Of<IDuplicateLinker>())
            .AddSingleton(Mock.Of<ITenantAccessor>())
            .AddScoped<IRecordChangePublisher, RecordChangePublisher>()
            .AddSingleton<IAuditContext>(new SystemAuditContext())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(cache.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), Insulin = 1 }, WriteOrigin.Live);

        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Treatments, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task A_write_clears_each_family_once_and_a_type_no_read_serves_clears_nothing()
    {
        var cache = new Mock<ITenantCache>();
        var invalidation = new LegacyReadCacheInvalidation(cache.Object, NullLogger<LegacyReadCacheInvalidation>.Instance);

        await invalidation.WrittenAsync([typeof(Bolus), typeof(CarbIntake), typeof(ApsSnapshot)]);

        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Treatments, It.IsAny<CancellationToken>()), Times.Once);
        cache.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_food_write_clears_the_treatments_family_a_treatment_is_served_through()
    {
        var cache = new Mock<ITenantCache>();
        var invalidation = new LegacyReadCacheInvalidation(cache.Object, NullLogger<LegacyReadCacheInvalidation>.Instance);

        await invalidation.WrittenAsync([typeof(Nocturne.Core.Models.Food)]);

        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Treatments, It.IsAny<CancellationToken>()), Times.Once);
        cache.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_placement_write_clears_the_treatments_family_its_event_is_served_through()
    {
        var cache = new Mock<ITenantCache>();
        var invalidation = new LegacyReadCacheInvalidation(cache.Object, NullLogger<LegacyReadCacheInvalidation>.Instance);

        await invalidation.WrittenAsync([typeof(SitePlacement)]);

        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Treatments, It.IsAny<CancellationToken>()), Times.Once);
        cache.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_failed_clear_does_not_fault_the_write()
    {
        var cache = new Mock<ITenantCache>();
        cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache down"));
        var invalidation = new LegacyReadCacheInvalidation(cache.Object, NullLogger<LegacyReadCacheInvalidation>.Instance);

        var write = () => invalidation.WrittenAsync([typeof(SensorGlucose)]);

        await write.Should().NotThrowAsync();
    }

    [Theory]
    [MemberData(nameof(RepositoryModels))]
    public async Task A_backfill_create_through_the_repository_reports_its_model(Type model)
    {
        var repository = Repository(model);
        var record = (IV4Record)Activator.CreateInstance(model)!;
        record.Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        await (Task)typeof(IV4Repository<>).MakeGenericType(model)
            .GetMethod(nameof(IV4Repository<Bolus>.CreateAsync))!
            .Invoke(repository, [record, WriteOrigin.Backfill, CancellationToken.None])!;

        _written.Models.Should().NotBeEmpty().And.OnlyContain(written => written == model);
    }

    public static TheoryData<Type> ProfileScopedRepositoryModels()
    {
        var data = new TheoryData<Type>();
        foreach (var model in ProfileScopedModels)
            data.Add(model);
        return data;
    }

    [Theory]
    [MemberData(nameof(ProfileScopedRepositoryModels))]
    public async Task A_profile_scoped_create_reports_its_model(Type model)
    {
        var repository = Repository(model);
        var record = (IV4Record)Activator.CreateInstance(model)!;
        record.Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        record.LegacyId = "doc:1";
        var interfaceType = typeof(IV4Repository<>).MakeGenericType(model);
        await (Task)interfaceType.GetMethod("CreateAsync")!
            .Invoke(repository, [record, WriteOrigin.Live, CancellationToken.None])!;
        _written.Models.Should().NotBeEmpty().And.OnlyContain(written => written == model);
    }

    [Fact]
    public async Task Setting_the_default_therapy_settings_reports_therapy_settings()
    {
        var repository = (TherapySettingsRepository)Repository(typeof(TherapySettings));
        var settings = await repository.CreateAsync(
            new TherapySettings { Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), ProfileName = "Default" },
            WriteOrigin.Live);
        _written.Models.Clear();

        await repository.SetDefaultAsync(settings.Id);

        _written.Models.Should().Equal(typeof(TherapySettings));
        _written.Models.Clear();

        await repository.SetDefaultAsync(settings.Id);

        _written.Models.Should().BeEmpty("the row was the default already");
    }

    [Fact]
    public async Task An_update_the_material_gate_does_not_count_still_reports()
    {
        var repository = (BolusRepository)Repository(typeof(Bolus));
        var bolus = await repository.CreateAsync(
            new Bolus { Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), Insulin = 1 }, WriteOrigin.Live);
        _written.Models.Clear();

        bolus.CorrelationId = Guid.NewGuid();
        await repository.UpdateAsync(bolus.Id, bolus, WriteOrigin.Live);

        _written.Models.Should().Equal(typeof(Bolus));
    }

    [Fact]
    public async Task A_delete_through_the_repository_reports_its_model()
    {
        var repository = (BolusRepository)Repository(typeof(Bolus));
        var bolus = await repository.CreateAsync(
            new Bolus { Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), Insulin = 1 }, WriteOrigin.Live);
        _written.Models.Clear();

        await repository.DeleteAsync(bolus.Id, WriteOrigin.Live);

        _written.Models.Should().Equal(typeof(Bolus));
    }

    [Fact]
    public async Task A_state_span_write_reports_state_spans()
    {
        var repository = ActivatorUtilities.CreateInstance<StateSpanRepository>(Services());

        await repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartTimestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc),
        }, WriteOrigin.Live);

        _written.Models.Should().NotBeEmpty().And.OnlyContain(written => written == typeof(StateSpan));
    }

    [Fact]
    public async Task A_food_breakdown_write_reports_treatment_foods()
    {
        var repository = ActivatorUtilities.CreateInstance<TreatmentFoodRepository>(Services());

        await repository.CreateAsync(new TreatmentFood { CarbIntakeId = Guid.NewGuid(), Carbs = 10 });

        _written.Models.Should().Equal(typeof(TreatmentFood));
    }

    [Fact]
    public async Task Settling_an_activations_end_reports_profile_activations()
    {
        var repository = (ProfileActivationRepository)Repository(typeof(ProfileActivation));
        var activation = await repository.CreateAsync(
            new ProfileActivation
            {
                Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc),
                BaseProfileName = "Default",
            },
            WriteOrigin.Live);
        _written.Models.Clear();

        await repository.SettleAsync(
            new Dictionary<Guid, DateTime?> { [activation.Id] = new DateTime(2026, 5, 1, 13, 0, 0, DateTimeKind.Utc) },
            new Dictionary<Guid, Guid?>());

        _written.Models.Should().Equal(typeof(ProfileActivation));
    }

    private IServiceProvider Services() =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<INocturneDbContextFactory>(new TestNocturneDbContextFactory(_context))
            .AddSingleton(Mock.Of<IDuplicateLinker>())
            .AddSingleton(Mock.Of<ITenantAccessor>())
            .AddSingleton<IAuditContext>(new SystemAuditContext())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ILegacyReadCacheInvalidation>(_written)
            .AddSingleton(_written.AsRecordChanges())
            .BuildServiceProvider();

    /// <summary>The concrete repository of <paramref name="model"/>, built as DI builds it.</summary>
    private object Repository(Type model)
    {
        var repositoryType = typeof(BolusRepository).Assembly.GetTypes().Single(t =>
            t is { IsClass: true, IsAbstract: false } && IsRepositoryOf(t, model));
        return ActivatorUtilities.CreateInstance(Services(), repositoryType);
    }

    private static bool IsRepositoryOf(Type type, Type model)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(V4RepositoryBase<,>))
                return t.GetGenericArguments()[0] == model;
        }

        return false;
    }
}
