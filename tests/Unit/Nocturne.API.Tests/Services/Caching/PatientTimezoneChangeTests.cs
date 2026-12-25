using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Migration;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Cache.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Caching;

/// <summary>
/// A change of the patient's timezone is announced once by the repository, whichever save path made it, and the
/// announcement alone triggers the reaction to it; a save that leaves the timezone as it was announces nothing.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PatientTimezoneChangeTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000c7");
    private static readonly Guid OwnerId = Guid.Parse("00000000-0000-0000-0000-0000000000c8");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly Mock<ITenantCache> _tenantCache = new();
    private readonly Mock<ITempBasalRateReresolver> _reresolver = new();
    private readonly List<RecordsChanged> _published = [];
    private readonly PatientRecordRepository _repo;

    public PatientTimezoneChangeTests()
    {
        _context = _db.CreateContext();
        var publisher = new RecordChangePublisher(
        [
            new Recorder(_published),
            new PatientTimezoneChangeSubscriber(_reresolver.Object),
        ]);
        _repo = new PatientRecordRepository(
            new TestNocturneDbContextFactory(_context), NullLogger<PatientRecordRepository>.Instance, publisher);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private sealed class Recorder(List<RecordsChanged> sink) : IRecordChangeSubscriber
    {
        public RecordChangeStage Stage => RecordChangeStage.Announce;

        public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
        {
            sink.Add(batch);
            return Task.CompletedTask;
        }
    }

    private PatientRecordController Controller() => new(
        _repo,
        Mock.Of<IPatientDeviceRepository>(),
        Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
        Mock.Of<IPatientInsulinRepository>(),
        Mock.Of<IDeviceService>(),
        Mock.Of<ISensorGlucoseRepository>(),
        Mock.Of<IDeviceReattributionService>(),
        Mock.Of<ISensorSessionInferenceRunner>(),
        Mock.Of<IDeviceTrackerProvisioner>(),
        new SettableTenantAccessor(new TenantContext(TenantId, "t", "T", true, IsDemo: false)),
        _tenantCache.Object,
        NullLogger<PatientRecordController>.Instance)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private UnitsAndTimezoneService Onboarding()
    {
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetAsync(OwnerId, It.IsAny<CancellationToken>())).ReturnsAsync(
            new SubjectRecord(OwnerId, "Owner", null, null, null, null, true, false, false, default, false, "approved",
                null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []));
        return new UnitsAndTimezoneService(
            subjects.Object, Mock.Of<ITenantService>(), _repo, Mock.Of<IConnectorConfigurationService>(),
            Mock.Of<IMigrationJobService>(), Mock.Of<ICacheService>(), new CacheFlights(), NullLogger<UnitsAndTimezoneService>.Instance);
    }

    private async Task SaveByAsync(string path, string? timezone)
    {
        if (path == "controller")
            await Controller().UpdatePatientRecord(new PatientRecord { Timezone = timezone });
        else
            await Onboarding().SetAsync(TenantId, OwnerId, "mmol", timezone!);
    }

    private void VerifyReacted(int times, int patientRecordClears = 0)
    {
        _tenantCache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.PatientRecord, It.IsAny<CancellationToken>()), Times.Exactly(patientRecordClears));
        _tenantCache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Exactly(patientRecordClears));
        _tenantCache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Wrapped, It.IsAny<CancellationToken>()), Times.Exactly(patientRecordClears));
        _reresolver.Verify(r => r.AfterProfilesChangedAsync(It.IsAny<CancellationToken>()), Times.Exactly(times));
        _tenantCache.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("controller")]
    [InlineData("onboarding")]
    public async Task ChangingTheTimezone_AnnouncesOnceAndRunsTheReactionBeforeTheSaveReturns(string path)
    {
        await _repo.GetOrCreateAsync();

        await SaveByAsync(path, "Australia/Sydney");

        _published.Should().ContainSingle().Which.Changes.Should().ContainSingle().Which.RecordType.Should().Be(typeof(PatientRecord));
        VerifyReacted(1);
    }

    [Theory]
    [InlineData("controller", "Australia/Sydney", "Europe/London")]
    [InlineData("controller", "Australia/Sydney", null)]
    [InlineData("onboarding", "Australia/Sydney", "Europe/London")]
    public async Task ChangingAStoredTimezone_AnnouncesOnce(string path, string stored, string? edited)
    {
        await StoreAsync(stored);

        await SaveByAsync(path, edited);

        _published.Should().ContainSingle();
        VerifyReacted(1);
    }

    [Theory]
    [InlineData("controller", "Australia/Sydney", "Australia/Sydney")]
    [InlineData("controller", null, null)]
    [InlineData("controller", null, "")]
    [InlineData("controller", "", null)]
    [InlineData("onboarding", "Australia/Sydney", "Australia/Sydney")]
    public async Task SavingTheSameTimezone_AnnouncesNothingAndReactsToNothing(string path, string? stored, string? edited)
    {
        await StoreAsync(stored);

        await SaveByAsync(path, edited);

        _published.Should().BeEmpty();
        VerifyReacted(0);
    }

    [Fact]
    public async Task ASaveOfAnotherFieldOfTheRecord_AnnouncesNothing()
    {
        var record = await _repo.GetOrCreateAsync();
        record.PreferredName = "Sam";
        await _repo.UpdateAsync(record, WriteOrigin.Live);
        await _repo.SetCarbAbsorptionRateAsync(30);

        _published.Should().BeEmpty();
        VerifyReacted(0);
    }

    [Fact]
    public async Task TheSubscriberReactsToABatchThatHoldsAPatientRecordAmongOtherTypes()
    {
        await new PatientTimezoneChangeSubscriber(_reresolver.Object)
            .OnChangedAsync(RecordsChanged.Written([typeof(TherapySettings), typeof(PatientRecord)]), CancellationToken.None);

        VerifyReacted(1);
    }

    [Fact]
    public async Task TheSubscriberReactsToNoOtherRecordType()
    {
        await new PatientTimezoneChangeSubscriber(_reresolver.Object)
            .OnChangedAsync(RecordsChanged.Written([typeof(TherapySettings)]), CancellationToken.None);

        VerifyReacted(0);
    }

    /// <summary>
    /// The repository takes its publisher as optional, so without the API's registrations a timezone change
    /// would announce nothing and every other test here would still pass.
    /// </summary>
    [Fact]
    public async Task TheApiRegistrationsGiveTheRepositoryAPublisherThatRunsTheReaction()
    {
        var services = new ServiceCollection().AddDomainServices().AddV4Infrastructure();
        Nocturne.Infrastructure.Data.Extensions.ServiceCollectionExtensions.AddV4Repositories(services);
        services
            .AddLogging()
            .AddSingleton<INocturneDbContextFactory>(new TestNocturneDbContextFactory(_context))
            .AddSingleton(Mock.Of<IDuplicateLinker>())
            .AddSingleton(Mock.Of<ITenantAccessor>())
            .AddScoped<IRecordChangePublisher, RecordChangePublisher>()
            .AddSingleton<IAuditContext>(new SystemAuditContext())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(_tenantCache.Object)
            .AddSingleton(_reresolver.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPatientRecordRepository>();
        var record = await repo.GetOrCreateAsync();
        record.Timezone = "Australia/Sydney";

        await repo.UpdateAsync(record, WriteOrigin.Live);

        VerifyReacted(1, patientRecordClears: 1);
    }

    private async Task StoreAsync(string? timezone)
    {
        var record = await _repo.GetOrCreateAsync();
        record.Timezone = timezone;
        await _repo.UpdateAsync(record, WriteOrigin.Live);
        _published.Clear();
        _tenantCache.Invocations.Clear();
        _reresolver.Invocations.Clear();
    }
}
