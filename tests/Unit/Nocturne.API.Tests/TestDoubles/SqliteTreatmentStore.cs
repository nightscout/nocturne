using Nocturne.Connectors.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A <see cref="TreatmentPublisher"/> over the real bolus, basal injection, temp basal, carb intake and blood glucose check repositories, on SQLite.</summary>
internal sealed class SqliteTreatmentStore : IDisposable
{
    private readonly SqliteTestDatabase _db =
        TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));

    public SqliteTreatmentStore()
    {
        Context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(Context);
        var linker = Mock.Of<IDuplicateLinker>();
        var audit = new AuditContext { IsSystem = true };
        var basalRates = new Mock<IBasalRateResolver>();
        basalRates.Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async (long _, long _, CancellationToken _) =>
            {
                if (WhileSettling is { } act)
                    await act();
                return (Func<long, double?>)(_ => null);
            });
        basalRates.Setup(r => r.FindBasalRatesAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<long> times, CancellationToken _) =>
            {
                if (WhileSettling is { } act)
                    await act();
                return new double?[times.Count];
            });
        TempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, Changes);
        var boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, Changes);
        var carbIntakes = CarbIntakes = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, Changes);
        var treatments = new Mock<ITreatmentService>().RunsConnectorWrites(SentToWriteBack.AddRange);
        treatments
            .Setup(t => t.DeleteFromSourceAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string source, IReadOnlySet<string> ids, CancellationToken ct) =>
                (SwitchedOffRecords.Types.Contains(typeof(Bolus)) ? 0 : await boluses.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, ct))
                + (SwitchedOffRecords.Types.Contains(typeof(CarbIntake)) ? 0 : await carbIntakes.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, ct)));
        Publisher = new TreatmentPublisher(
            treatments.Object,
            TestLegacyRepositories.Of(
                boluses: boluses,
                carbIntakes: carbIntakes,
                bgChecks: new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, Changes),
                tempBasals: TempBasals),
            new BasalInjectionRepository(contexts, audit, NullLogger<BasalInjectionRepository>.Instance, Changes),
            Insulins = new PatientInsulinRepository(contexts, NullLogger<PatientInsulinRepository>.Instance, TimeProvider.System),
            basalRates.Object, new ScheduleConvention(),
            Mock.Of<IPatientDeviceStamper>(),
            TestAuditHorizon.NeverPurged(),
            audit,
            Skips,
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<TreatmentPublisher>.Instance);
    }

    public NocturneDbContext Context { get; }

    public TreatmentPublisher Publisher { get; }

    public TempBasalRepository TempBasals { get; }

    public CarbIntakeRepository CarbIntakes { get; }

    public PatientInsulinRepository Insulins { get; }

    public PublishSkipTally Skips { get; } = new();

    /// <summary>What the temp basal writes announced.</summary>
    public RecordingRecordChanges Changes { get; } = new();

    public List<IV4Record> SentToWriteBack { get; } = [];

    /// <summary>Runs while the publisher looks up the scheduled rates of spans it is about to write.</summary>
    public Func<Task>? WhileSettling { get; set; }

    public void Dispose()
    {
        Context.Dispose();
        _db.Dispose();
    }
}
