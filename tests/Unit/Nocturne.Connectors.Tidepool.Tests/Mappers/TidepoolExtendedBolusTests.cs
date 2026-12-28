using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Mappers;

public class TidepoolExtendedBolusTests
{
    [Theory]
    [InlineData("dual/square", 2.0, 4.0, BolusType.Dual, 2.0)]
    [InlineData("dual/square", null, 4.0, BolusType.Dual, null)]
    [InlineData("square", null, 4.0, BolusType.Square, null)]
    [InlineData("square", 0.0, 4.0, BolusType.Square, null)]
    [InlineData(null, null, 4.0, BolusType.Square, null)]
    [InlineData("normal", 2.0, null, BolusType.Normal, null)]
    [InlineData(null, 0.5, 0.5, BolusType.Dual, 0.5)]
    [InlineData(null, null, 0.5, BolusType.Square, null)]
    [InlineData(null, 2.0, 0.0, BolusType.Normal, null)]
    public void KeepsThePartGivenAtOnce_OnlyOfADualBolus(
        string? subType, double? normal, double? extended, BolusType type, double? immediate)
    {
        TidepoolBolus[] boluses =
        [
            new() { Id = "b1", SubType = subType, Normal = normal, Extended = extended, DurationMs = 7_200_000, Time = DateTime.UtcNow },
        ];

        var bolus = new TidepoolV4TreatmentMapper(NullLogger.Instance, "tidepool-connector").MapTreatments(boluses, []).Boluses.Single();

        (bolus.BolusType, bolus.ImmediateInsulin, bolus.Duration).Should().Be((type, immediate, 120d));
    }
}
