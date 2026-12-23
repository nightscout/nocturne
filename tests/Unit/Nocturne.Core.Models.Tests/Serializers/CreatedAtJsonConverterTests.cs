using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests.Serializers;

[Trait("Category", "Unit")]
public class CreatedAtJsonConverterTests
{
    [Theory]
    [InlineData("1760000000000", "2025-10-09T08:53:20.000Z")]
    [InlineData("1760000000123.9", "2025-10-09T08:53:20.123Z")]
    [InlineData("1e300", null)]
    [InlineData("null", null)]
    [InlineData("\"2025-10-09T08:53:20+02:00\"", "2025-10-09T08:53:20+02:00")]
    [InlineData("\"1760000000000\"", "1760000000000")]
    [InlineData("\"garbage\"", "garbage")]
    public void ADeviceStatusCreatedAt_IsReadAsTheInstantANumberNames_AndAStringAsSent(string sent, string? read) =>
        JsonSerializer.Deserialize<DeviceStatus>($$"""{"created_at":{{sent}}}""")!.CreatedAt.Should().Be(read);

    [Fact]
    public void ATreatmentsNumericCreatedAt_IsItsTime() =>
        JsonSerializer.Deserialize<Treatment>("""{"created_at":1760000000000}""")!.Mills.Should().Be(1760000000000);

    [Theory]
    [InlineData("true")]
    [InlineData("{}")]
    public void AnythingElse_IsRefused(string sent)
    {
        var read = () => JsonSerializer.Deserialize<DeviceStatus>($$"""{"created_at":{{sent}}}""");

        read.Should().Throw<JsonException>();
    }
}
