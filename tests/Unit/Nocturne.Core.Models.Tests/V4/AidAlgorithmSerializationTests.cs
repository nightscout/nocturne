using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class AidAlgorithmSerializationTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Rockit_IsReadAndWrittenByName()
    {
        JsonSerializer.Deserialize<AidAlgorithm>("\"Rockit\"", Options).Should().Be(AidAlgorithm.Rockit);
        JsonSerializer.Serialize(AidAlgorithm.Rockit, Options).Should().Be("\"Rockit\"");
    }

    /// <summary>
    /// A client may send the number, so a new value goes last and every earlier one keeps its own.
    /// </summary>
    [Fact]
    public void EveryValueKeepsItsNumber()
    {
        Enum.GetValues<AidAlgorithm>().ToDictionary(a => a, a => (int)a).Should().Equal(
            new Dictionary<AidAlgorithm, int>
            {
                [AidAlgorithm.OpenAps] = 0,
                [AidAlgorithm.AndroidAps] = 1,
                [AidAlgorithm.Loop] = 2,
                [AidAlgorithm.Trio] = 3,
                [AidAlgorithm.IAPS] = 4,
                [AidAlgorithm.ControlIQ] = 5,
                [AidAlgorithm.CamAPSFX] = 6,
                [AidAlgorithm.Omnipod5Algorithm] = 7,
                [AidAlgorithm.MedtronicSmartGuard] = 8,
                [AidAlgorithm.None] = 9,
                [AidAlgorithm.Unknown] = 10,
                [AidAlgorithm.Rockit] = 11,
            });
    }
}
