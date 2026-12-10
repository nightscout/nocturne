using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ApsStoredColumnsDeviceCobTests
{
    private const long Status = 1_750_000_200_000;
    private const long Minute = 60 * 1000;

    private static string Iso(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).ToString("O");

    [Fact]
    public void Loop_reports_the_column_dated_by_the_cob_timestamp()
    {
        var facts = new ApsCobFacts(AidAlgorithm.Loop, LoopCobTimestamp: Iso(Status - 4 * Minute));

        ApsStoredColumns.DeviceCob(12, Status, facts).Should().Be((12.0, Status - 4 * Minute));
    }

    [Fact]
    public void Loop_with_no_column_reports_none()
    {
        ApsStoredColumns.DeviceCob(null, Status, new ApsCobFacts(AidAlgorithm.Loop)).Should().BeNull();
    }

    [Fact]
    public void The_later_command_that_carries_a_cob_wins_and_suggested_wins_a_tie()
    {
        var later = new ApsCobFacts(
            EnactedCob: 30, EnactedTimestamp: Iso(Status - 3 * Minute),
            SuggestedCob: 40, SuggestedTimestamp: Iso(Status - 5 * Minute));
        var tied = later with { SuggestedTimestamp = Iso(Status - 3 * Minute) };

        ApsStoredColumns.DeviceCob(99, Status, later)!.Value.Cob.Should().Be(30);
        ApsStoredColumns.DeviceCob(99, Status, tied)!.Value.Cob.Should().Be(40);
    }

    [Fact]
    public void A_command_without_a_cob_is_not_a_candidate()
    {
        var facts = new ApsCobFacts(
            EnactedCob: 30, EnactedTimestamp: Iso(Status - 3 * Minute),
            SuggestedTimestamp: Iso(Status - 1 * Minute));

        ApsStoredColumns.DeviceCob(null, Status, facts).Should().Be((30.0, Status - 3 * Minute));
    }

    [Fact]
    public void A_command_without_a_timestamp_is_dated_by_the_status()
    {
        ApsStoredColumns.DeviceCob(null, Status, new ApsCobFacts(EnactedCob: 30))
            .Should().Be((30.0, Status));
    }

    [Fact]
    public void A_native_snapshot_with_no_command_cob_keeps_its_column_dated_by_the_status()
    {
        var facts = new ApsCobFacts(SuggestedTimestamp: Iso(Status - 3 * Minute));

        ApsStoredColumns.DeviceCob(25, Status, facts).Should().Be((25.0, Status));
        ApsStoredColumns.DeviceCob(25, Status, default).Should().Be((25.0, Status));
        ApsStoredColumns.DeviceCob(null, Status, facts).Should().BeNull();
    }

    [Fact]
    public void A_decomposed_status_with_no_command_cob_reports_none_whatever_its_column_holds()
    {
        var facts = new ApsCobFacts(FromDeviceStatus: true, SuggestedTimestamp: Iso(Status - 3 * Minute));

        ApsStoredColumns.DeviceCob(40, Status, facts).Should().BeNull();
        ApsStoredColumns.DeviceCob(40, Status, new ApsCobFacts(FromDeviceStatus: true)).Should().BeNull();
    }

    [Fact]
    public void A_decomposed_loop_status_reports_its_column()
    {
        var facts = new ApsCobFacts(AidAlgorithm.Loop, FromDeviceStatus: true);

        ApsStoredColumns.DeviceCob(12, Status, facts).Should().Be((12.0, Status));
    }

    [Fact]
    public void The_point_of_a_snapshot_carries_the_facts_its_stored_columns_hold()
    {
        var snapshot = new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Status).UtcDateTime,
            AidAlgorithm = AidAlgorithm.OpenAps,
            LegacyId = "abc",
            Cob = 5,
            EnactedJson = """{"COB":30,"timestamp":"2025-06-15T15:00:00Z"}""",
            SuggestedJson = """{"timestamp":"2025-06-15T15:01:00Z"}""",
        };

        var point = ApsStoredColumns.IobCobPoint(snapshot);

        point.Cob.Should().Be(5);
        point.CobFacts.Should().Be(new ApsCobFacts(
            AidAlgorithm.OpenAps, true, null, 30, "2025-06-15T15:00:00Z", null, "2025-06-15T15:01:00Z"));
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop, "2025-06-15T15:00:00Z")]
    [InlineData(AidAlgorithm.OpenAps, null)]
    public void Only_a_loop_snapshot_carries_the_timestamp_of_its_loop_cob(AidAlgorithm algorithm, string? expected)
    {
        var snapshot = new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Status).UtcDateTime,
            AidAlgorithm = algorithm,
            LoopJson = """{"cob":{"cob":12,"timestamp":"2025-06-15T15:00:00Z"}}""",
        };

        ApsStoredColumns.IobCobPoint(snapshot).CobFacts.LoopCobTimestamp.Should().Be(expected);
    }

    private static ApsCobFacts FactsOf(string? suggested = null, string? enacted = null, string? loop = null,
        AidAlgorithm algorithm = AidAlgorithm.OpenAps) =>
        ApsStoredColumns.IobCobPoint(new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Status).UtcDateTime,
            AidAlgorithm = algorithm,
            SuggestedJson = suggested,
            EnactedJson = enacted,
            LoopJson = loop,
        }).CobFacts;

    [Fact]
    public void A_command_field_of_another_type_does_not_cost_the_command_its_cob()
    {
        var facts = FactsOf(suggested: """{"COB":25,"timestamp":"2025-06-15T15:00:00Z","duration":30.5}""");

        facts.SuggestedCob.Should().Be(25);
        facts.SuggestedTimestamp.Should().Be("2025-06-15T15:00:00Z");
    }

    [Theory]
    [InlineData("""{"COB":"25"}""")]
    [InlineData("""{"COB":null}""")]
    [InlineData("""{"COB":true}""")]
    [InlineData("""{"COB":[1]}""")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void A_cob_that_is_not_a_number_is_not_read(string? command)
    {
        FactsOf(suggested: command).SuggestedCob.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"timestamp":"2025-06-15T15:00:00Z"}""", "2025-06-15T15:00:00Z")]
    [InlineData("""{"timestamp":1718000000000}""", "1718000000000")]
    [InlineData("""{"timestamp":1.50}""", "1.50")]
    [InlineData("""{"timestamp":1e3}""", "1000")]
    [InlineData("""{"timestamp":true}""", "true")]
    [InlineData("""{"timestamp":null}""", null)]
    [InlineData("""{}""", null)]
    public void A_timestamp_reads_as_the_text_postgres_returns(string command, string? expected)
    {
        FactsOf(enacted: command).EnactedTimestamp.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"cob":{"cob":1,"timestamp":"2025-06-15T15:00:00Z"},"iob":{"iob":"x"}}""", "2025-06-15T15:00:00Z")]
    [InlineData("""{"cob":{"timestamp":1718000000000}}""", "1718000000000")]
    [InlineData("""{"cob":"text"}""", null)]
    [InlineData("""{"cob":[1]}""", null)]
    [InlineData("""{"iob":{}}""", null)]
    [InlineData("[]", null)]
    [InlineData("not json", null)]
    public void A_loop_cob_timestamp_is_read_from_the_cob_object(string loop, string? expected)
    {
        FactsOf(loop: loop, algorithm: AidAlgorithm.Loop).LoopCobTimestamp.Should().Be(expected);
    }

    [Theory]
    [InlineData("12.5", 12.5)]
    [InlineData("30", 30.0)]
    [InlineData("1e2", 100.0)]
    [InlineData("0", 0.0)]
    [InlineData("1e-400", 0.0)]
    [InlineData("1e400", null)]
    [InlineData("-1e400", null)]
    [InlineData("text", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_cob_is_a_finite_double_or_none(string? text, double? expected)
    {
        ApsStoredColumns.ParseNumber(text).Should().Be(expected);
    }

    [Fact]
    public void A_command_cob_beyond_the_double_range_is_no_cob()
    {
        FactsOf(suggested: """{"COB":1e400}""").SuggestedCob.Should().BeNull();
    }
}
