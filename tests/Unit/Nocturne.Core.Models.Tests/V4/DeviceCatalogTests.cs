using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class DeviceCatalogTests
{
    [Fact]
    public void GetAll_ShouldReturnAllEntries()
    {
        var entries = DeviceCatalog.GetAll();
        entries.Should().NotBeEmpty();
    }

    [Fact]
    public void GetAll_ShouldContainBothCgmsAndPumps()
    {
        var entries = DeviceCatalog.GetAll();
        entries.Should().Contain(e => e.Category == DeviceCategory.CGM);
        entries.Should().Contain(e => e.Category == DeviceCategory.InsulinPump);
    }

    [Fact]
    public void GetById_ShouldReturnMatchingEntry()
    {
        var entry = DeviceCatalog.GetById("dexcom-g7");
        entry.Should().NotBeNull();
        entry!.Name.Should().Be("Dexcom G7");
        entry.Category.Should().Be(DeviceCategory.CGM);
    }

    [Fact]
    public void GetById_ShouldReturnNullForUnknownId()
    {
        var entry = DeviceCatalog.GetById("nonexistent");
        entry.Should().BeNull();
    }

    [Fact]
    public void GetByCategory_ShouldFilterCorrectly()
    {
        var cgms = DeviceCatalog.GetByCategory(DeviceCategory.CGM);
        cgms.Should().OnlyContain(e => e.Category == DeviceCategory.CGM);
    }

    [Fact]
    public void GetByCategory_ForUnsupportedCategory_ShouldReturnEmpty()
    {
        var meters = DeviceCatalog.GetByCategory(DeviceCategory.GlucoseMeter);
        meters.Should().BeEmpty();
    }

    [Fact]
    public void CgmEntries_ShouldHaveCgmProperties()
    {
        var cgms = DeviceCatalog.GetByCategory(DeviceCategory.CGM);
        cgms.Where(e => e.Id != "custom-cgm")
            .Should().OnlyContain(e => e.Cgm != null);
    }

    [Fact]
    public void PumpEntries_ShouldNotHaveCgmProperties()
    {
        var pumps = DeviceCatalog.GetByCategory(DeviceCategory.InsulinPump);
        pumps.Should().OnlyContain(e => e.Cgm == null);
    }

    [Fact]
    public void CgmWithSeparateTransmitter_ShouldHaveTransmitterDuration()
    {
        var g6 = DeviceCatalog.GetById("dexcom-g6");
        g6.Should().NotBeNull();
        g6!.Cgm!.HasSeparateTransmitter.Should().BeTrue();
        g6.Cgm.TransmitterDurationDays.Should().NotBeNull();
    }

    [Fact]
    public void CgmWithoutSeparateTransmitter_ShouldNotHaveTransmitterDuration()
    {
        var g7 = DeviceCatalog.GetById("dexcom-g7");
        g7.Should().NotBeNull();
        g7!.Cgm!.HasSeparateTransmitter.Should().BeFalse();
        g7.Cgm.TransmitterDurationDays.Should().BeNull();
    }

    [Theory]
    [InlineData("dexcom-g7", 10, 30, 5)]
    [InlineData("dexcom-g7-15-day", 15, 60, 5)]
    [InlineData("libre-3", 14, 60, 1)]
    [InlineData("libre-3-plus", 15, 60, 1)]
    public void SensorWearAndWarmup_MatchLabelling(string id, int days, int warmupMinutes, int intervalMinutes)
    {
        var cgm = DeviceCatalog.GetById(id)!.Cgm!;
        cgm.SensorDurationDays.Should().Be(days);
        cgm.WarmupMinutes.Should().Be(warmupMinutes);
        cgm.UpdateIntervalMinutes.Should().Be(intervalMinutes);
        cgm.HasSeparateTransmitter.Should().BeFalse();
    }

    [Fact]
    public void OnlyTheDexcomG7Sensors_CarryAGracePeriod()
    {
        DeviceCatalog.GetByCategory(DeviceCategory.CGM)
            .Where(e => e.Cgm?.GraceHours is not null)
            .Select(e => (e.Id, e.Cgm!.GraceHours))
            .Should().BeEquivalentTo([("dexcom-g7", (int?)12), ("dexcom-g7-15-day", (int?)12), ("dexcom-one-plus", (int?)12)]);
    }

    [Fact]
    public void AllEntries_ShouldHaveUniqueIds()
    {
        var entries = DeviceCatalog.GetAll();
        entries.Select(e => e.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void EveryCataloguedPump_HasADisposableSite()
    {
        DeviceCatalog.GetByCategory(DeviceCategory.InsulinPump)
            .Where(e => e.Pump is not null)
            .Should().OnlyContain(e => e.Pump!.Components.Any(c =>
                c.Lifecycle == ComponentLifecycle.Disposable && c.Provides.Contains(PumpCapability.Site)));
    }

    [Fact]
    public void EveryDisposable_HasALifespanAndAnEventThatReplacesIt()
    {
        DeviceCatalog.GetAll()
            .SelectMany(e => e.Pump?.Components ?? [])
            .Where(c => c.Lifecycle == ComponentLifecycle.Disposable)
            .Should().OnlyContain(c => c.LifespanHours > 0 && c.ResetBy.Count > 0);
    }

    [Theory]
    [InlineData("omnipod-5", "pod", new[] { DeviceEventType.SiteChange, DeviceEventType.PodChange, DeviceEventType.PodActivated })]
    [InlineData("tandem-tslim-x2", "infusion-set", new[] { DeviceEventType.SiteChange, DeviceEventType.CannulaChange })]
    [InlineData("tandem-tslim-x2", "reservoir", new[] { DeviceEventType.InsulinChange, DeviceEventType.ReservoirChange })]
    public void APart_IsReplacedByTheEventsOfItsOwnKindOfPump(string id, string key, DeviceEventType[] resets)
    {
        DeviceCatalog.GetById(id)!.Pump!.Components.Single(c => c.Key == key).ResetBy.Should().BeEquivalentTo(resets);
    }

    [Fact]
    public void ComponentKeys_AreUniqueWithinEachPump()
    {
        DeviceCatalog.GetAll()
            .Where(e => e.Pump is not null)
            .Should().OnlyContain(e => e.Pump!.Components.Select(c => c.Key).Distinct().Count() == e.Pump.Components.Count);
    }

    [Fact]
    public void APartThatProvidesPower_SaysHow()
    {
        DeviceCatalog.GetAll()
            .SelectMany(e => e.Pump?.Components ?? [])
            .Where(c => c.Provides.Contains(PumpCapability.Power))
            .Should().OnlyContain(c => c.Power != null);
    }

    [Theory]
    [InlineData("omnipod-5", true)]
    [InlineData("medtrum-nano", true)]
    [InlineData("beta-bionics-mint", true)]
    [InlineData("equil", false)]
    [InlineData("accu-chek-solo", false)]
    [InlineData("tandem-tslim-x2", false)]
    public void IsPatch_MeansOneDisposableIsTheSiteAndTheReservoir(string id, bool isPatch)
    {
        DeviceCatalog.GetById(id)!.Pump!.IsPatch.Should().Be(isPatch);
    }

    [Theory]
    [InlineData("eversense-365", "Eversense 365", 365)]
    [InlineData("eversense-e3", "Eversense E3", 180)]
    public void EversenseSensors_CarryTheirLabelledLifeAndARechargeableTransmitterYear(string id, string name, int days)
    {
        var entry = DeviceCatalog.GetById(id)!;
        entry.Name.Should().Be(name);
        entry.Manufacturer.Should().Be("Senseonics");
        entry.Cgm!.SensorDurationDays.Should().Be(days);
        entry.Cgm.WarmupMinutes.Should().Be(24 * 60);
        entry.Cgm.UpdateIntervalMinutes.Should().Be(5);
        entry.Cgm.HasSeparateTransmitter.Should().BeTrue();
        entry.Cgm.TransmitterDurationDays.Should().Be(365);
    }

    [Fact]
    public void Twiist_IsATubedPumpWithAnInfusionSetAndACartridgeChangedEvery72Hours()
    {
        var entry = DeviceCatalog.GetById("twiist")!;
        entry.Name.Should().Be("twiist");
        entry.Manufacturer.Should().Be("Sequel");
        entry.Category.Should().Be(DeviceCategory.InsulinPump);
        entry.Pump!.IsPatch.Should().BeFalse();
        entry.Pump.Components.Select(c => (c.Kind, c.LifespanHours)).Should().BeEquivalentTo(
            [(PumpComponentKind.InfusionSet, (int?)72), (PumpComponentKind.Reservoir, (int?)72)]);
    }

    [Fact]
    public void OnlyTheEversenseSensors_AreImplanted()
    {
        DeviceCatalog.GetByCategory(DeviceCategory.CGM)
            .Where(e => e.Cgm?.IsImplanted == true)
            .Select(e => e.Id)
            .Should().BeEquivalentTo(["eversense-365", "eversense-e3"]);
    }

    [Theory]
    [InlineData("Dexcom G6", "dexcom-g6")]
    [InlineData("G6", "dexcom-g6")]
    [InlineData("dexcom g7", "dexcom-g7")]
    [InlineData("Dexcom G7 15 Day", "dexcom-g7-15-day")]
    [InlineData("Dexcom ONE", "dexcom-one")]
    [InlineData("Dexcom ONE+", "dexcom-one-plus")]
    [InlineData("Abbott FreeStyle Libre 3", "libre-3")]
    [InlineData("FreeStyle Libre 3 Plus", "libre-3-plus")]
    [InlineData("Libre 2", "libre-2")]
    [InlineData("Medtronic Guardian 4", "medtronic-guardian-4")]
    [InlineData("Dexcom", null)]
    [InlineData("Dexcom G7 Pro", null)]
    [InlineData("CamAPS Dexcom G6", null)]
    [InlineData("FreeStyle Libre 2/3", null)]
    [InlineData("FreeStyle Libre", null)]
    [InlineData("Libre", null)]
    [InlineData("Custom CGM", null)]
    [InlineData("YpsoPump", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void FindCgm_TakesOnlyAFullModelName(string? model, string? id) =>
        (DeviceCatalog.FindCgm(model)?.Id).Should().Be(id);

    [Fact]
    public void FindCgm_FindsEveryCgmButTheFirstLibreByItsOwnName()
    {
        var cgms = DeviceCatalog.GetAll().Where(entry => entry.Cgm is not null && entry.Id != "libre-1").ToList();

        cgms.Select(entry => DeviceCatalog.FindCgm(entry.Name)?.Id).Should().Equal(cgms.Select(entry => entry.Id));
    }
}
