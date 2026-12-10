using System.Text.Json;
using Nocturne.API.Configuration;

namespace Nocturne.API.Tests.Configuration;

public class DeviceStatusUploaderBatteryBodyTests
{
    private static DeviceStatus Read(string body) =>
        NightscoutJsonBody.ReadObject<DeviceStatus>(JsonDocument.Parse(body).RootElement)!;

    [Theory]
    [InlineData("""{"uploaderBattery":65,"uploader":{}}""")]
    [InlineData("""{"uploader":{},"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65,"uploader":null}""")]
    [InlineData("""{"uploader":null,"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65,"uploader":{"name":"phone"}}""")]
    [InlineData("""{"uploader":{"name":"phone"},"uploaderBattery":65}""")]
    public void UploaderBattery_SurvivesAnyOrderAndAnEmptyOrNullUploader(string body) =>
        Read(body).UploaderBattery.Should().Be(65);

    [Fact]
    public void UploaderBattery_AfterAnUploader_KeepsTheRestOfIt()
    {
        var status = Read("""{"uploader":{"name":"phone","battery":1},"uploaderBattery":65}""");

        status.Uploader!.Name.Should().Be("phone");
        status.Uploader.Battery.Should().Be(1);
        status.UploaderBattery.Should().Be(65);
    }

    [Fact]
    public void AapsBody_IsServedWithItsFlattenedBattery()
    {
        var served = NightscoutJsonBody.ToServed(Read("""{"uploaderBattery":65,"uploader":{}}"""));

        served["uploaderBattery"]!.GetValue<int>().Should().Be(65);
    }
}
