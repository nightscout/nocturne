using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>An <see cref="IIobCobReader"/> over no treatments and no device, for tests that do not read IOB or COB.</summary>
public static class TestIobCobReader
{
    public static IIobCobReader Empty()
    {
        var reader = new Mock<IIobCobReader>();
        reader
            .Setup(r => r.ReadInputsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => NoInputs());
        reader
            .Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new IobCobReading(new IobResult { Iob = 0 }, new CobResult(), NoInputs()));
        reader
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new IobCobReading(new IobResult { Iob = 0 }, new CobResult(), NoInputs()));
        reader
            .Setup(r => r.ReadDeviceTotalsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new IobCobReading(new IobResult { Iob = 0 }, null, NoInputs()));
        return reader.Object;
    }

    private static IobCobInputs NoInputs() =>
        new(new List<Bolus>(), new List<TempBasal>(), new List<CarbIntake>(), PumpSuspensions.None);
}
