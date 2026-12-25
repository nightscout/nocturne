using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

[Trait("Category", "Unit")]
public class GlookoV4TreatmentMapperManualInsulinTests
{
    private readonly GlookoV4TreatmentMapper _mapper;

    public GlookoV4TreatmentMapperManualInsulinTests()
    {
        var logger = Mock.Of<ILogger>();
        var config = new GlookoConnectorConfiguration();
        var timeMapper = OneZoneGlookoTime.Unzoned(config, logger);
        _mapper = new GlookoV4TreatmentMapper("glooko-connector", timeMapper, logger);
    }

    #region MapV3ManualInsulin — gkInsulinBasal

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBasal_CreatesBasalInjection()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 22, Name = "Tresiba®U100" }
        ]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections.Should().HaveCount(1);
        basalInjections[0].Units.Should().Be(22);
        basalInjections[0].LegacyId.Should().StartWith("glooko_");
        boluses.Should().BeEmpty();
    }

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBasal_SkipsZeroUnits()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 0, Name = "Tresiba®U100" }
        ]);

        var (basalInjections, _) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections.Should().BeEmpty();
    }

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBasal_ResolvesLongActingInsulinContext()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 18, Name = "Tresiba®U100" }
        ]);

        var (basalInjections, _) = _mapper.MapV3ManualInsulin(graphData);

        var context = basalInjections[0].InsulinContext;
        context.Should().NotBeNull();
        context.InsulinName.Should().Contain("Tresiba");
        context.Dia.Should().Be(42.0);
        context.Curve.Should().Be("bilinear");
        context.Concentration.Should().Be(100);
    }

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBasal_DeterministicLegacyId()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 22, Name = "Tresiba®U100" }
        ]);

        var (first, _) = _mapper.MapV3ManualInsulin(graphData);
        var (second, _) = _mapper.MapV3ManualInsulin(graphData);

        first[0].LegacyId.Should().Be(second[0].LegacyId);
    }

    #endregion

    #region MapV3ManualInsulin — gkInsulinBolus

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBolus_CreatesBolus()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 4.5, Name = "Admelog®" }
        ]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses.Should().HaveCount(1);
        boluses[0].Insulin.Should().Be(4.5);
        boluses[0].BolusType.Should().Be(BolusType.Normal);
        boluses[0].Automatic.Should().BeFalse();
        boluses[0].InsulinType.Should().Be("Admelog®");
        boluses[0].LegacyId.Should().StartWith("glooko_");
        basalInjections.Should().BeEmpty();
    }

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBolus_ResolvesRapidActingInsulinContext()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 3, Name = "Admelog®" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        var context = boluses[0].InsulinContext;
        context.Should().NotBeNull();
        context!.InsulinName.Should().Contain("Admelog");
        context.Dia.Should().Be(4.0);
        context.Curve.Should().Be("rapid-acting");
        context.Concentration.Should().Be(100);
    }

    [Fact]
    public void MapV3ManualInsulin_GkInsulinBolus_SkipsZeroUnits()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 0, Name = "Admelog®" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses.Should().BeEmpty();
    }

    #endregion

    #region MapV3ManualInsulin — mixed

    [Fact]
    public void MapV3ManualInsulin_BothSeries_MapsIndependently()
    {
        var graphData = BuildGraphData(
            gkInsulinBasal: [
                new GlookoV3InsulinDataPoint { X = 1714300000, Value = 22, Name = "Tresiba®U100" }
            ],
            gkInsulinBolus: [
                new GlookoV3InsulinDataPoint { X = 1714301000, Value = 5, Name = "Admelog®" },
                new GlookoV3InsulinDataPoint { X = 1714302000, Value = 3, Name = "Admelog®" }
            ]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections.Should().HaveCount(1);
        boluses.Should().HaveCount(2);
    }

    [Fact]
    public void MapV3ManualInsulin_NullSeries_ReturnsEmpty()
    {
        var graphData = new GlookoV3GraphResponse { Series = null };

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections.Should().BeEmpty();
        boluses.Should().BeEmpty();
    }

    [Fact]
    public void MapV3ManualInsulin_EmptySeries_ReturnsEmpty()
    {
        var graphData = BuildGraphData();

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections.Should().BeEmpty();
        boluses.Should().BeEmpty();
    }

    #endregion

    #region ResolveInsulinContext — concentration variants

    [Fact]
    public void MapV3ManualInsulin_TresibaU200_MatchesU200Variant()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 30, Name = "Tresiba®U200" }
        ]);

        var (basalInjections, _) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections[0].InsulinContext!.Concentration.Should().Be(200);
        basalInjections[0].InsulinContext!.InsulinName.Should().Contain("U200");
    }

    [Fact]
    public void MapV3ManualInsulin_TresibaU100_MatchesBaseVariant()
    {
        var graphData = BuildGraphData(gkInsulinBasal: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 30, Name = "Tresiba®U100" }
        ]);

        var (basalInjections, _) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections[0].InsulinContext!.Concentration.Should().Be(100);
        basalInjections[0].InsulinContext!.InsulinName.Should().NotContain("U200");
    }

    [Fact]
    public void MapV3ManualInsulin_HumalogU200_MatchesU200Variant()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 5, Name = "Humalog®U200" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses[0].InsulinContext!.Concentration.Should().Be(200);
    }

    [Fact]
    public void MapV3ManualInsulin_HumalogNoSuffix_MatchesBaseU100()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 5, Name = "Humalog®" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses[0].InsulinContext!.Concentration.Should().Be(100);
    }

    [Fact]
    public void MapV3ManualInsulin_LyumjevU200_MatchesU200Variant()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 5, Name = "Lyumjev®U200" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses[0].InsulinContext!.Concentration.Should().Be(200);
        boluses[0].InsulinContext!.Curve.Should().Be("ultra-rapid");
    }

    [Fact]
    public void MapV3ManualInsulin_HumulinRU500_MatchesU500Variant()
    {
        var graphData = BuildGraphData(gkInsulinBolus: [
            new GlookoV3InsulinDataPoint { X = 1714300000, Value = 10, Name = "Humulin®R U500" }
        ]);

        var (_, boluses) = _mapper.MapV3ManualInsulin(graphData);

        boluses[0].InsulinContext!.Concentration.Should().Be(500);
        boluses[0].InsulinContext!.Dia.Should().Be(5.0);
    }

    #endregion

    #region ResolveInsulinContext: an insulin Glooko does not name

    [Theory]
    [InlineData("Insulin Glargine", "Insulin Glargine")]
    [InlineData("Insulin Lispro", "Insulin Lispro")]
    [InlineData("Humulin® N", "Humulin® N")]
    [InlineData("Custom", "Custom")]
    [InlineData("Humalog Mix75/25", "Humalog Mix75/25")]
    [InlineData("Humalog Mix 50/50", "Humalog Mix 50/50")]
    [InlineData("Humalog®MIX75/25", "Humalog®MIX75/25")]
    [InlineData("NovoLog Mix 70/30", "NovoLog Mix 70/30")]
    [InlineData("Fiaspart", "Fiaspart")]
    [InlineData("Lantusa", "Lantusa")]
    [InlineData("NovoLogue", "NovoLogue")]
    public void MapV3ManualInsulin_AnInsulinNotInTheCatalog_KeepsItsNameWithNoCurve(string glookoName, string expectedName)
    {
        var graphData = BuildGraphData(
            gkInsulinBasal: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 10, Name = glookoName }],
            gkInsulinBolus: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 3, Name = glookoName }]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        foreach (var context in new[] { basalInjections[0].InsulinContext, boluses[0].InsulinContext })
        {
            context.Should().NotBeNull();
            context!.InsulinName.Should().Be(expectedName);
            context.Dia.Should().Be(0);
            context.Peak.Should().Be(0);
        }
        boluses[0].InsulinType.Should().Be(glookoName);
    }

    [Fact]
    public void MapV3ManualInsulin_NullInsulinName_HasNoInsulinContext()
    {
        var graphData = BuildGraphData(
            gkInsulinBasal: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 10, Name = null }],
            gkInsulinBolus: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 3, Name = null }]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        basalInjections[0].InsulinContext.Should().BeNull();
        boluses[0].InsulinContext.Should().BeNull();
    }

    #endregion

    #region ResolveInsulinContext — known insulins

    [Theory]
    [InlineData("Lantus®", "Lantus (Insulin Glargine)", 24.0, 100)]
    [InlineData("Levemir®", "Levemir (Insulin Detemir)", 18.0, 100)]
    [InlineData("Toujeo®", "Toujeo (Insulin Glargine)", 36.0, 300)]
    [InlineData("NovoRapid®", "NovoRapid (Insulin Aspart)", 4.0, 100)]
    [InlineData("NovoRapid", "NovoRapid (Insulin Aspart)", 4.0, 100)]
    [InlineData("Humalog", "Humalog (Insulin Lispro)", 4.0, 100)]
    [InlineData("Fiasp®", "Fiasp (Faster Aspart)", 3.5, 100)]
    [InlineData("HumalogU200", "Humalog U200 (Insulin Lispro)", 4.0, 200)]
    [InlineData("Humalog KwikPen", "Humalog (Insulin Lispro)", 4.0, 100)]
    [InlineData("Tresiba U100", "Tresiba (Insulin Degludec)", 42.0, 100)]
    [InlineData("Humulin R", "Humulin R (Regular)", 5.0, 100)]
    [InlineData("Humulin R U-500", "Humulin R U500 (Regular)", 5.0, 500)]
    [InlineData("Humalog U-200 KwikPen", "Humalog U200 (Insulin Lispro)", 4.0, 200)]
    [InlineData("HUMALOGU200", "Humalog U200 (Insulin Lispro)", 4.0, 200)]
    [InlineData("HumalogU10", "Humalog U10 (Insulin Lispro)", 4.0, 10)]
    [InlineData("NovoRapidU40", "NovoRapid U40 (Insulin Aspart)", 4.0, 40)]
    [InlineData("HumalogU200KwikPen", "Humalog U200 (Insulin Lispro)", 4.0, 200)]
    [InlineData("NovoLog®", "NovoRapid (Insulin Aspart)", 4.0, 100)]
    [InlineData("novolog", "NovoRapid (Insulin Aspart)", 4.0, 100)]
    [InlineData("Liprolog", "Humalog (Insulin Lispro)", 4.0, 100)]
    [InlineData("Basaglar KwikPen", "Lantus (Insulin Glargine)", 24.0, 100)]
    [InlineData("Semglee®", "Lantus (Insulin Glargine)", 24.0, 100)]
    public void MapV3ManualInsulin_KnownInsulins_MatchCorrectly(
        string glookoName, string expectedCatalogName, double expectedDia, int expectedConcentration)
    {
        // Use basal series for long-acting, bolus series for rapid-acting
        var isLongActing = expectedDia > 10;
        var graphData = isLongActing
            ? BuildGraphData(gkInsulinBasal: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 10, Name = glookoName }])
            : BuildGraphData(gkInsulinBolus: [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 5, Name = glookoName }]);

        var (basalInjections, boluses) = _mapper.MapV3ManualInsulin(graphData);

        var context = isLongActing ? basalInjections[0].InsulinContext! : boluses[0].InsulinContext!;
        context.InsulinName.Should().Be(expectedCatalogName);
        context.Dia.Should().Be(expectedDia);
        context.Concentration.Should().Be(expectedConcentration);
    }

    #endregion

    #region Helpers

    private static GlookoV3GraphResponse BuildGraphData(
        GlookoV3InsulinDataPoint[]? gkInsulinBasal = null,
        GlookoV3InsulinDataPoint[]? gkInsulinBolus = null)
    {
        return new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                GkInsulinBasal = gkInsulinBasal,
                GkInsulinBolus = gkInsulinBolus,
            }
        };
    }

    #endregion
}
