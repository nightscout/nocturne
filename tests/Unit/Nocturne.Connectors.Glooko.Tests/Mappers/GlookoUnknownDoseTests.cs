using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// A bolus whose delivered amount is unknown is left out and counted, and its programmed amount is never stored.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoUnknownDoseTests
{
    private const string Delivered = "deliveredBolus";
    private const string Automatic = "automaticBolus";
    private const string Injection = "injectionBolus";

    private readonly GlookoV4TreatmentMapper _mapper = new(
        "glooko-connector",
        OneZoneGlookoTime.Unzoned(),
        NullLogger.Instance);

    private static GlookoV3GraphResponse Graph(string series, params string[] points) =>
        JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            $"{{\"series\":{{\"{series}\":[{string.Join(",", points)}]}}}}")!;

    [Fact]
    public void An_interrupted_v3_bolus_is_stored_with_the_delivered_amount()
    {
        var graph = Graph(Delivered,
            """{"x":1782000000,"y":6.0,"data":{"programmedUnits":6.0,"deliveredUnits":1.5}}""");

        _mapper.MapV3Boluses(graph).boluses.Should().ContainSingle().Which.Insulin.Should().Be(1.5);
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should()
            .Equal(new GlookoV3BolusDoses(Delivered, 1, 0, 0, 0, 0, 0, 1));
    }

    [Theory]
    [InlineData(Delivered)]
    [InlineData(Automatic)]
    [InlineData(Injection)]
    public void A_v3_bolus_with_only_a_programmed_amount_is_left_out(string series)
    {
        var graph = Graph(series,
            """{"x":1782000000,"y":6.0,"data":{"programmedUnits":6.0}}""",
            """{"x":1782003600,"y":1.5,"data":{"programmedUnits":6.0,"deliveredUnits":null}}""");

        _mapper.MapV3Boluses(graph).boluses.Should().BeEmpty();
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should()
            .Equal(new GlookoV3BolusDoses(series, 2, 2, 2, 0, 2, 0, 0));
    }

    [Theory]
    [InlineData(Delivered)]
    [InlineData(Automatic)]
    [InlineData(Injection)]
    public void A_v3_bolus_with_neither_amount_takes_the_value_of_the_graph(string series)
    {
        var graph = Graph(series,
            """{"x":1782000000,"y":2.5}""",
            """{"x":1782003600,"y":3.5,"data":{"carbsInput":0}}""");

        _mapper.MapV3Boluses(graph).boluses.Select(b => b.Insulin).Should().Equal(2.5, 3.5);
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should()
            .Equal(new GlookoV3BolusDoses(series, 2, 2, 0, 2, 0, 0, 0));
    }

    [Theory]
    [InlineData("""{"x":1782000000}""", 1)]
    [InlineData("""{"x":1782000000,"y":null}""", 1)]
    [InlineData("""{"x":1782000000,"y":-1.0}""", 1)]
    [InlineData("""{"x":1782000000,"y":2.0,"data":{"deliveredUnits":-1.0}}""", 0)]
    public void A_v3_bolus_with_a_missing_or_negative_dose_is_counted(string point, int withoutDelivered)
    {
        var graph = Graph(Delivered, point);

        _mapper.MapV3Boluses(graph).boluses.Should().BeEmpty();
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should()
            .Equal(new GlookoV3BolusDoses(Delivered, 1, withoutDelivered, 0, 0, 1, 0, 0));
    }

    [Theory]
    [InlineData("1.5", "6.0", "1.5", 1, 0)]
    [InlineData("6.0", "6.0", "1.5", 0, 1)]
    [InlineData("6.0", "6.0", "6.0", 0, 0)]
    [InlineData("3.0", "6.0", "1.5", 0, 0)]
    [InlineData("1.5", "null", "1.5", 0, 0)]
    [InlineData("6.0", "6.0", "null", 0, 0)]
    [InlineData("null", "6.0", "1.5", 0, 0)]
    [InlineData("0.30000000000000004", "6.0", "0.3", 1, 0)]
    [InlineData("1.00", "1.01", "1.00", 1, 0)]
    [InlineData("0.08", "6.0", "0.075", 1, 0)]
    public void The_graph_value_counts_for_the_one_amount_it_agrees_with(
        string y, string programmed, string delivered, int graphIsDelivered, int graphIsProgrammed)
    {
        var graph = Graph(Delivered,
            $"{{\"x\":1782000000,\"y\":{y},\"data\":{{\"programmedUnits\":{programmed},\"deliveredUnits\":{delivered}}}}}");

        var doses = GlookoV4TreatmentMapper.V3BolusDoses(graph).Should().ContainSingle().Subject;

        doses.GraphIsDelivered.Should().Be(graphIsDelivered);
        doses.GraphIsProgrammed.Should().Be(graphIsProgrammed);
    }

    [Theory]
    [InlineData(Delivered, "6.0")]
    [InlineData(Automatic, "0.5")]
    [InlineData(Injection, "6.0")]
    public void The_row_of_a_v3_bolus_with_only_a_programmed_amount_is_named_by_the_id_it_was_stored_under(
        string series, string units)
    {
        var unknown = Graph(series,
            $$$"""{"x":1782000000,"y":4.0,"data":{"programmedUnits":{{{units}}},"carbsInput":30}}""");
        var asStored = Graph(series,
            $$$"""{"x":1782000000,"y":4.0,"data":{"deliveredUnits":{{{units}}},"carbsInput":30}}""");

        var (key, row) = _mapper.LeftOutRows(unknown).Should().ContainSingle().Subject;

        _mapper.DoseRecords(unknown).Should().ContainSingle(dose => dose.IsUnread).Which.Key.Should().Be(key);
        var stored = _mapper.MapV3Boluses(asStored).boluses.Single();
        row.LegacyId.Should().Be(stored.LegacyId);
        row.Timestamp.Should().Be(stored.Timestamp);
    }

    [Theory]
    [InlineData("""{"x":1782000000,"y":6.0,"data":{"programmedUnits":6.0,"deliveredUnits":1.5}}""")]
    [InlineData("""{"x":1782000000,"y":6.0,"data":{"programmedUnits":6.0,"deliveredUnits":0}}""")]
    [InlineData("""{"x":1782000000,"y":2.5}""")]
    [InlineData("""{"x":1782000000,"y":30.0,"data":{"programmedUnits":0,"carbsInput":30}}""")]
    [InlineData("""{"x":1782000000,"y":2.0,"data":{"deliveredUnits":-1.0}}""")]
    [InlineData("""{"x":1782000000}""")]
    public void A_v3_bolus_that_is_published_or_was_never_stored_names_no_left_out_row(string point)
    {
        _mapper.LeftOutRows(Graph(Delivered, point)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(4, 30)]
    [InlineData(0.5, 1)]
    public void The_rows_of_a_v2_bolus_deleted_at_Glooko_are_named_by_the_ids_they_were_stored_under(double units, double grams)
    {
        GlookoBatchData Batch(bool deleted) => new()
        {
            NormalBoluses =
            [
                new GlookoBolus
                {
                    Timestamp = "2026-06-20T12:00:00.000Z", InsulinDelivered = units, CarbsInput = grams, SoftDeleted = deleted,
                },
            ],
        };

        var (boluses, carbs) = _mapper.LeftOutRows(Batch(deleted: true));

        var (storedBoluses, storedCarbs, _) = _mapper.MapBatchData(Batch(deleted: false));
        boluses.Should().ContainSingle().Which.LegacyId.Should().Be(storedBoluses.Single().LegacyId);
        boluses[0].Timestamp.Should().Be(storedBoluses.Single().Timestamp);
        carbs.Should().ContainSingle().Which.LegacyId.Should().Be(storedCarbs.Single().LegacyId);
        carbs[0].Timestamp.Should().Be(storedCarbs.Single().Timestamp);

        var (live, liveCarbs) = _mapper.LeftOutRows(Batch(deleted: false));
        live.Should().BeEmpty();
        liveCarbs.Should().BeEmpty();
    }

    [Fact]
    public void A_deleted_v2_bolus_that_lost_its_amounts_or_its_time_names_no_row()
    {
        var batch = new GlookoBatchData
        {
            NormalBoluses =
            [
                new GlookoBolus { Timestamp = "2026-06-20T12:00:00.000Z", SoftDeleted = true },
                new GlookoBolus { InsulinDelivered = 4, CarbsInput = 30, SoftDeleted = true },
            ],
        };

        var (boluses, carbs) = _mapper.LeftOutRows(batch);

        boluses.Should().BeEmpty();
        carbs.Should().BeEmpty();
    }

    private static GlookoFood Food(string? guid, double? carbs, bool deleted, string name = "Toast") => new()
    {
        Guid = guid,
        Timestamp = "2026-06-20T12:00:00.000Z",
        Carbs = carbs,
        Name = name,
        SoftDeleted = deleted,
    };

    private List<CarbIntake> CarbsOf(params GlookoFood[] foods) =>
        _mapper.MapBatchData(new GlookoBatchData { Foods = foods }).carbs;

    private List<CarbIntake> LeftOutCarbsOf(params GlookoFood[] foods) =>
        _mapper.LeftOutRows(new GlookoBatchData { Foods = foods }).carbs;

    [Theory]
    [InlineData("food-1", 20.0)]
    [InlineData("food-1", null)]
    [InlineData(null, 20.0)]
    public void The_carbs_of_a_v2_food_deleted_at_Glooko_are_named_by_the_id_they_were_stored_under(
        string? guid, double? carbsOfTheDeleted)
    {
        var stored = CarbsOf(Food(guid, 20, deleted: false)).Single();

        var row = LeftOutCarbsOf(Food(guid, carbsOfTheDeleted, deleted: true)).Should().ContainSingle().Subject;

        row.LegacyId.Should().Be(stored.LegacyId);
        row.Timestamp.Should().Be(stored.Timestamp);
        LeftOutCarbsOf(Food(guid, 20, deleted: false)).Should().BeEmpty();
    }

    [Fact]
    public void A_deleted_v2_food_with_no_guid_and_no_carbs_names_no_row()
    {
        LeftOutCarbsOf(Food(null, null, deleted: true)).Should().BeEmpty();
    }

    [Fact]
    public void A_deleted_v2_food_does_not_name_the_row_of_a_live_one()
    {
        LeftOutCarbsOf(Food("food-1", 20, deleted: true), Food("food-1", 25, deleted: false)).Should().BeEmpty();
    }

    [Fact]
    public void The_rows_of_live_and_deleted_twins_with_no_guid_are_all_named_once()
    {
        var stored = CarbsOf(
            Food(null, 20, deleted: false, "Apple"),
            Food(null, 20, deleted: false, "Bread"),
            Food(null, 20, deleted: false, "Milk")).Select(carb => carb.LegacyId);
        GlookoFood[] now =
        [
            Food(null, 20, deleted: true, "Apple"),
            Food(null, 20, deleted: false, "Bread"),
            Food(null, 20, deleted: true, "Milk"),
        ];

        CarbsOf(now).Concat(LeftOutCarbsOf(now)).Select(carb => carb.LegacyId).Should().BeEquivalentTo(stored);
    }

    [Fact]
    public void A_v3_bolus_that_delivered_nothing_is_neither_stored_nor_counted()
    {
        var graph = Graph(Delivered,
            """{"x":1782000000,"y":6.0,"data":{"programmedUnits":6.0,"deliveredUnits":0}}""");

        _mapper.MapV3Boluses(graph).boluses.Should().BeEmpty();
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should().ContainSingle().Which.Unknown.Should().Be(0);
    }

    [Fact]
    public void A_v3_record_of_carbs_with_a_programmed_amount_of_0_is_not_counted()
    {
        var graph = Graph(Delivered,
            """{"x":1782000000,"y":30.0,"data":{"programmedUnits":0,"carbsInput":30}}""");

        var (boluses, carbs, _) = _mapper.MapV3Boluses(graph);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.Carbs.Should().Be(30);
        GlookoV4TreatmentMapper.V3BolusDoses(graph).Should()
            .Equal(new GlookoV3BolusDoses(Delivered, 1, 1, 1, 0, 0, 0, 0));
    }

    [Fact]
    public void The_carbs_of_a_v3_bolus_with_an_unknown_dose_keep_the_id_they_were_stored_under()
    {
        var unknown = Graph(Delivered,
            """{"x":1782000000,"y":4.0,"data":{"programmedUnits":6.0,"carbsInput":30}}""");
        var known = Graph(Delivered,
            """{"x":1782000000,"y":4.0,"data":{"deliveredUnits":6.0,"carbsInput":30}}""");

        var (_, carbs, batches) = _mapper.MapV3Boluses(unknown);

        var carb = carbs.Should().ContainSingle().Subject;
        carb.Carbs.Should().Be(30);
        carb.CorrelationId.Should().BeNull();
        carb.LegacyId.Should().Be(_mapper.MapV3Boluses(known).carbs.Single().LegacyId);
        batches.Should().BeEmpty();
    }

    [Fact]
    public void A_v2_bolus_with_no_delivered_amount_is_counted_and_keeps_its_carbs()
    {
        static GlookoBatchData Batch(string bolus) => JsonSerializer.Deserialize<GlookoBatchData>(
            $"{{\"normalBoluses\":[{bolus}]}}")!;

        const string time = "\"timestamp\":\"2026-06-20T12:00:00.000Z\"";
        var absent = Batch($"{{{time},\"programmedUnits\":6.0,\"carbsInput\":30}}");
        var zero = Batch($"{{{time},\"programmedUnits\":6.0,\"insulinDelivered\":0,\"carbsInput\":30}}");
        var others = Batch(
            $"{{{time},\"insulinDelivered\":null}},{{{time},\"insulinDelivered\":-1}},{{{time},\"softDeleted\":true}}");

        var (boluses, carbs, _) = _mapper.MapBatchData(absent);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.LegacyId
            .Should().Be(_mapper.MapBatchData(zero).carbs.Single().LegacyId);
        _mapper.DoseRecords(absent).Count(d => d.IsUnread).Should().Be(1);
        _mapper.DoseRecords(zero).Count(d => d.IsUnread).Should().Be(0);
        _mapper.MapBatchData(others).boluses.Should().BeEmpty();
        _mapper.DoseRecords(others).Count(d => d.IsUnread).Should().Be(2);
    }

    [Theory]
    [InlineData("", 1, null)]
    [InlineData(",\"value\":null,\"y\":null", 1, null)]
    [InlineData(",\"value\":-1", 1, null)]
    [InlineData(",\"value\":1e400", 1, null)]
    [InlineData(",\"value\":0", 0, null)]
    [InlineData(",\"value\":0,\"y\":4", 0, null)]
    [InlineData(",\"y\":0", 0, null)]
    [InlineData(",\"y\":4", 0, 4.0)]
    [InlineData(",\"value\":3,\"y\":4", 0, 3.0)]
    public void A_v3_pen_dose_with_no_amount_is_left_out_and_counted(string amounts, int counted, double? stored)
    {
        var point = $"{{\"x\":1779230416,\"name\":\"Admelog\"{amounts}}}";
        var graph = JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            $"{{\"series\":{{\"gkInsulinBasal\":[{point},null],\"gkInsulinBolus\":[{point},null]}}}}")!;
        double[] units = stored is { } known ? [known] : [];

        var (basals, boluses) = _mapper.MapV3ManualInsulin(graph);

        basals.Select(b => b.Units).Should().Equal(units);
        boluses.Select(b => b.Insulin).Should().Equal(units);
        _mapper.DoseRecords("basal", graph.Series!.GkInsulinBasal).Count(d => d.IsUnread).Should().Be(counted);
        _mapper.DoseRecords("bolus", graph.Series.GkInsulinBolus).Count(d => d.IsUnread).Should().Be(counted);
    }

    [Theory]
    [InlineData("", 1, null)]
    [InlineData(",\"insulinDelivered\":null", 1, null)]
    [InlineData(",\"insulinDelivered\":-1", 1, null)]
    [InlineData(",\"softDeleted\":true", 0, null)]
    [InlineData(",\"insulinDelivered\":0", 0, null)]
    [InlineData(",\"insulinDelivered\":3", 0, 3.0)]
    public void An_ssv2_pen_dose_with_no_amount_is_left_out_and_counted(string fields, int counted, double? stored)
    {
        var doses = JsonSerializer.Deserialize<GlookoInjectionInsulin[]>(
            $"[{{\"timestamp\":\"2026-06-20T12:00:00.000Z\",\"guid\":\"a\"{fields}}},null]")!;
        double[] units = stored is { } known ? [known] : [];

        var (basals, boluses) = _mapper.MapSsv2InjectionInsulin(doses, doses);

        basals.Select(b => b.Units).Should().Equal(units);
        boluses.Select(b => b.Insulin).Should().Equal(units);
        _mapper.DoseRecords("pen", doses).Count(d => d.IsUnread).Should().Be(counted);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"softDeleted\":true", false)]
    public void A_dose_with_an_amount_and_no_readable_time_is_left_out_and_counted(string fields, bool counted)
    {
        var doses = JsonSerializer.Deserialize<GlookoInjectionInsulin[]>(
            $"[{{\"timestamp\":\"someday\",\"guid\":\"a\",\"insulinDelivered\":3{fields}}}]")!;

        _mapper.MapSsv2InjectionInsulin(doses, []).basalInjections.Should().BeEmpty();
        var dose = _mapper.DoseRecords("pen", doses).Should().ContainSingle().Subject;
        (dose.IsUnread, dose.At).Should().Be((counted, null));
    }

    [Fact]
    public void An_ssv2_logged_dose_with_no_amount_is_left_out_and_counted_by_its_type()
    {
        static string Event(string fields) => $"{{\"display_time\":\"2026-06-20T12:00:00.000Z\"{fields}}}";
        var events = JsonSerializer.Deserialize<GlookoSsv2InsulinEvent[]>("[" + string.Join(",",
            Event(",\"insulin_type\":\"long_acting\""),
            Event(",\"insulin_type\":\"fast_acting\",\"insulin\":null"),
            Event(",\"insulin\":-1"),
            Event(",\"insulin_type\":\"long_acting\",\"insulin\":0"),
            Event(",\"insulin_type\":\"fast_acting\",\"insulin\":0"),
            Event(",\"insulin_type\":\"long_acting\",\"soft_deleted\":true"),
            "null") + "]")!;

        var (basals, boluses) = _mapper.MapSsv2InsulinEvents(events);

        basals.Should().BeEmpty();
        boluses.Should().BeEmpty();
        var logged = _mapper.DoseRecords(events);
        logged.Basals.Count(d => d.IsUnread).Should().Be(1);
        logged.Boluses.Count(d => d.IsUnread).Should().Be(2);
    }

    [Theory]
    [InlineData("", 1, null)]
    [InlineData(",\"insulinDelivered\":null,\"initialDelivery\":null,\"extendedDelivery\":null", 1, null)]
    [InlineData(",\"initialDelivery\":0", 1, null)]
    [InlineData(",\"insulinDelivered\":-1,\"extendedDelivery\":-1", 1, null)]
    [InlineData(",\"softDeleted\":true", 0, null)]
    [InlineData(",\"insulinDelivered\":0", 0, null)]
    [InlineData(",\"initialDelivery\":0,\"extendedDelivery\":0", 0, null)]
    [InlineData(",\"extendedDelivery\":2.5", 0, 2.5)]
    [InlineData(",\"insulinDelivered\":3,\"initialDelivery\":1,\"extendedDelivery\":4", 0, 3.0)]
    [InlineData(",\"insulinDelivered\":0.8,\"initialDelivery\":0.5,\"extendedDelivery\":1.5", 0, 0.8)]
    [InlineData(",\"extendedDelivery\":0", 1, null)]
    public void An_extended_bolus_with_no_amount_is_left_out_and_counted(string fields, int counted, double? stored)
    {
        var extended = JsonSerializer.Deserialize<GlookoExtendedBolus[]>(
            $"[{{\"timestamp\":\"2026-06-20T12:00:00.000Z\",\"guid\":\"a\"{fields}}},null]")!;
        double[] units = stored is { } known ? [known] : [];

        _mapper.MapSsv2ExtendedBoluses(extended).boluses.Select(b => b.Insulin).Should().Equal(units);
        _mapper.DoseRecords(extended).Count(d => d.IsUnread).Should().Be(counted);
    }

    [Fact]
    public void The_log_says_how_the_totals_of_extended_boluses_compare_with_their_parts()
    {
        static GlookoExtendedBolus Extended(double? total, double? initial, double? extended, bool deleted = false) => new()
        {
            PumpTimestamp = "2026-06-20T18:00:00.000Z",
            InsulinDelivered = total,
            InitialDelivery = initial,
            ExtendedDelivery = extended,
            SoftDeleted = deleted,
        };
        var log = new ListLogger();

        new GlookoV4TreatmentMapper("glooko-connector", OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration()), log)
            .MapSsv2ExtendedBoluses([
                Extended(null, 1, 2), Extended(-1, 1, null),
                Extended(0, 1, 2), Extended(0, 1, 2), Extended(0, 1, 2),
                Extended(0.3, 0.1, 0.2),
                Extended(2, 1, 2), Extended(2, 1, 2), Extended(0.5, 1, 2), Extended(2.5, 1, 2),
                Extended(1, 1, 2), Extended(1, 1, 2), Extended(1, 1, 2), Extended(1, 1, 2), Extended(1, 1, 2), Extended(1, 1, 2),
                Extended(4, 1, 2), Extended(5, 1, 2), Extended(4, 1, 2), Extended(4, 1, 2), Extended(4, 1, 2),
                Extended(4, null, null), Extended(4, 1, 2, deleted: true),
            ]);

        log.Messages.Should().ContainSingle(message => message.Contains("with parts")).Which.Should().EndWith(
            "21 extended boluses with parts: 2 not known, 3 sent as 0, 1 equal to the parts, 6 equal to only the first part, 4 otherwise below them, 5 above them");
    }

    [Fact]
    public void A_v2_bolus_deleted_at_Glooko_stores_no_dose_and_no_carbs()
    {
        var bolus = new GlookoBolus
        {
            Timestamp = "2026-06-20T12:00:00.000Z",
            InsulinDelivered = 4,
            CarbsInput = 30,
            SoftDeleted = true,
        };

        var (boluses, carbs, batches) = _mapper.MapBatchData(new GlookoBatchData { NormalBoluses = [bolus] });

        boluses.Should().BeEmpty();
        carbs.Should().BeEmpty();
        batches.Should().BeEmpty();
    }
}
