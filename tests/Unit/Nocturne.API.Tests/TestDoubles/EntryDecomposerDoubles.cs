using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.TestDoubles;

internal static class EntryDecomposerDoubles
{
    /// <summary>Decomposes <paramref name="entry"/> as an upload of one.</summary>
    public static async Task<DecompositionResult> DecomposeAsync(
        this EntryDecomposer decomposer, Entry entry, WriteOrigin origin, CancellationToken ct = default) =>
        await decomposer.DecomposeBatchAsync([entry], origin, ct);

    /// <summary>A decomposer whose every collaborator is a loose double unless the test names it.</summary>
    public static EntryDecomposer Build(
        ISensorGlucoseRepository? sensorGlucose = null,
        IMeterGlucoseRepository? meterGlucose = null,
        ICalibrationRepository? calibration = null,
        IGlucoseProcessingResolver? glucoseResolver = null,
        IPatientDeviceStamper? stamper = null,
        IAuditContext? audit = null,
        IDecomposedEntryKeys? keys = null,
        TimeProvider? time = null,
        ILogger<EntryDecomposer>? logger = null) =>
        new(
            sensorGlucose ?? Mock.Of<ISensorGlucoseRepository>(),
            meterGlucose ?? Mock.Of<IMeterGlucoseRepository>(),
            calibration ?? Mock.Of<ICalibrationRepository>(),
            glucoseResolver ?? Mock.Of<IGlucoseProcessingResolver>(),
            stamper ?? Mock.Of<IPatientDeviceStamper>(),
            audit ?? new AuditContext(),
            Mock.Of<INocturneDbContextFactory>(),
            keys ?? Mock.Of<IDecomposedEntryKeys>(),
            time ?? TimeProvider.System,
            logger ?? NullLogger<EntryDecomposer>.Instance);
}
