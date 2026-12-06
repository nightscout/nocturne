using System.Text.Json;
using Nocturne.API.Tests.TestDoubles;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

public class DeviceStatusDecomposerClosedLoopTests
{
    private static V4Models.ApsSnapshot Snapshot(DeviceStatus ds) =>
        DeviceStatusDecomposerDoubles.Build().MapToApsSnapshot(ds, null, null, null)!;

    private static DeviceStatus Trio(string? dosingMode) => JsonSerializer.Deserialize<DeviceStatus>($$"""
        {
          "mills": 1700000000000,
          "device": "Trio",
          "openaps": {
            "version": "1.0.2",
            "iob": { "iob": 1.25, "time": "2023-11-14T12:00:00Z" }
            {{(dosingMode is null ? "" : $", \"dosingMode\": \"{dosingMode}\"")}}
          }
        }
        """)!;

    private static DeviceStatus Aaps(string? pumpStatus) => new()
    {
        Mills = 1700000000000,
        Device = "openaps://Samsung",
        Uploader = new UploaderStatus { Name = "AndroidAPS" },
        OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.2 } },
        Pump = new PumpStatus { Status = new PumpStatusDetails { Status = pumpStatus } },
    };

    [Theory]
    [InlineData("closed", true)]
    [InlineData("open", false)]
    [InlineData("basalTesting", false)]
    [InlineData(null, null)]
    [InlineData("somethingNew", null)]
    public void Trio_StoresTheLoopStateItsDosingModeNames(string? dosingMode, bool? expected)
    {
        var snapshot = Snapshot(Trio(dosingMode));

        snapshot.AidAlgorithm.Should().Be(V4Models.AidAlgorithm.Trio);
        snapshot.ClosedLoop.Should().Be(expected);
    }

    [Theory]
    [InlineData("Closed Loop", true)]
    [InlineData("Boucle Fermée", true)]
    [InlineData("Zamknięta pętla", true)]
    [InlineData("Low Glucose Suspend", true)]
    [InlineData("Open Loop", false)]
    [InlineData("Loop chiuso", true)]
    [InlineData("Loop suspended", false)]
    [InlineData("Pump suspended", false)]
    [InlineData("Pompa wstrzymana", false)]
    [InlineData("Pump disconnected", false)]
    [InlineData("Pompa odłączona", false)]
    [InlineData("Normal", null)]
    [InlineData(null, null)]
    public void Aaps_StoresTheLoopStateItsPumpStatusNames(string? pumpStatus, bool? expected)
    {
        var snapshot = Snapshot(Aaps(pumpStatus));

        snapshot.AidAlgorithm.Should().Be(V4Models.AidAlgorithm.AndroidAps);
        snapshot.ClosedLoop.Should().Be(expected);
    }

    [Fact]
    public void Aaps_WithNoPump_StoresNoLoopState()
    {
        var ds = Aaps(null);
        ds.Pump = null;

        Snapshot(ds).ClosedLoop.Should().BeNull();
    }

    [Fact]
    public void Trio_IgnoresThePumpStatus_ForItsLoopState()
    {
        var ds = Trio("closed");
        ds.Pump = new PumpStatus { Status = new PumpStatusDetails { Status = "Open Loop" } };

        Snapshot(ds).ClosedLoop.Should().BeTrue();
    }

    [Fact]
    public void Trio_KeepsItsDosingModeInTheStoredExtras()
    {
        var snapshot = Snapshot(Trio("open"));

        JsonSerializer.SerializeToElement(snapshot.AdditionalProperties!["uploaded:openaps"])
            .GetProperty("dosingMode").GetString().Should().Be("open");
    }

    [Theory]
    [InlineData("Open Loop", false)]
    [InlineData("normal", null)]
    public void AnOpenApsLabelledStatus_ReadsItsPumpStatusByTheAapsTable(string pumpStatus, bool? expected)
    {
        var ds = Aaps(pumpStatus);
        ds.Uploader = null;

        var snapshot = Snapshot(ds);

        snapshot.AidAlgorithm.Should().Be(V4Models.AidAlgorithm.OpenAps);
        snapshot.ClosedLoop.Should().Be(expected);
    }

    [Fact]
    public void VanillaOpenAps_StoresNoLoopState()
    {
        var ds = new DeviceStatus
        {
            Mills = 1700000000000,
            Device = "openaps://rig",
            OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.2 } },
        };

        var snapshot = Snapshot(ds);

        snapshot.AidAlgorithm.Should().Be(V4Models.AidAlgorithm.OpenAps);
        snapshot.ClosedLoop.Should().BeNull();
    }

    [Fact]
    public void Loop_LeavesTheLoopStateToTheStamp()
    {
        var ds = new DeviceStatus { Mills = 1700000000000, Device = "loop://iPhone", Loop = new LoopStatus() };

        Snapshot(ds).ClosedLoop.Should().BeNull();
    }
}
