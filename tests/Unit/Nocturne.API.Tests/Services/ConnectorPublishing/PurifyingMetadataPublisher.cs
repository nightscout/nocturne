using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A <see cref="MetadataPublisher"/> over the real <see cref="DocumentProcessingService"/>, with the stores a
/// test names and a mock for the rest, for the tests that pin what a connector's publish stores purified.
/// </summary>
internal static class PurifyingMetadataPublisher
{
    public static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    public static MetadataPublisher Create(
        IProfileWriteService? profiles = null,
        IFoodService? foods = null,
        IConnectorFoodEntryService? connectorFoodEntries = null,
        IStateSpanService? stateSpans = null,
        INoteRepository? notes = null,
        ISystemEventRepository? systemEvents = null,
        ISleepService? sleep = null,
        NocturneDbContext? activationContext = null,
        ITenantOwnerResolver? tenantOwner = null,
        AuditContext? audit = null,
        PublishSkipTally? skips = null)
    {
        var contexts = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"purifying-metadata-publisher-{Guid.NewGuid():N}").Options).AsFactory();
        return new MetadataPublisher(
            profiles ?? Mock.Of<IProfileWriteService>(),
            foods ?? Mock.Of<IFoodService>(),
            connectorFoodEntries ?? Mock.Of<IConnectorFoodEntryService>(),
            Mock.Of<IActivityService>(),
            ActivityDecomposerDoubles.Build(),
            stateSpans ?? Mock.Of<IStateSpanService>(),
            systemEvents ?? Mock.Of<ISystemEventRepository>(),
            notes ?? Mock.Of<INoteRepository>(),
            Mock.Of<IBodyWeightService>(),
            Mock.Of<IStepCountService>(),
            Mock.Of<IHeartRateService>(),
            sleep ?? Mock.Of<ISleepService>(),
            tenantOwner ?? Mock.Of<ITenantOwnerResolver>(),
            tenantOwner is null ? new SettableTenantAccessor() : SettableTenantAccessor.Resolved(),
            new DecomposedActivityKeys(contexts, TimeProvider.System),
            activationContext is null ? Mock.Of<IProfileActivationRepository>() : ProfileActivationTestDeps.Repository(activationContext),
            activationContext is null
                ? ProfileActivationTestDeps.Writer(Mock.Of<IProfileActivationRepository>(), TempBasalTestDeps.NoReresolution())
                : ProfileActivationTestDeps.Writer(activationContext),
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ITherapySettingsRepository>(),
            TestAuditHorizon.NeverPurged(),
            audit ?? new AuditContext(),
            skips ?? new PublishSkipTally(),
            Processing,
            NullLogger<MetadataPublisher>.Instance);
    }
}
