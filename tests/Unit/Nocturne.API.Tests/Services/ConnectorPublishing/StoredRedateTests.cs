using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

public class StoredRedateTests
{
    private static readonly DateTime Noon = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    private static BolusCalculation Calculation(DateTime at, int offset) =>
        new() { Timestamp = at, UtcOffset = offset, CarbInput = 20, LegacyId = "tandem_boluscalc_7_50" };

    [Fact]
    public void A_record_takes_the_time_and_offset_its_source_now_reads_and_keeps_everything_else()
    {
        var stored = Calculation(Noon, -300);
        var mapped = Calculation(Noon.AddHours(-1), -240);
        mapped.CarbInput = 40;

        StoredRedate.Record(stored, mapped).Should().BeTrue();

        stored.Should().Match<BolusCalculation>(c => c.Timestamp == Noon.AddHours(-1) && c.UtcOffset == -240 && c.CarbInput == 20);
    }

    [Theory]
    [InlineData(0, -300, false)]
    [InlineData(-60, -300, true)]
    [InlineData(0, -240, true)]
    public void A_record_moves_when_its_time_or_its_offset_differs(int minutes, int offset, bool moves)
    {
        var stored = Calculation(Noon, -300);

        StoredRedate.Record(stored, Calculation(Noon.AddMinutes(minutes), offset)).Should().Be(moves);

        (stored.Timestamp, stored.UtcOffset).Should().Be((Noon.AddMinutes(minutes), offset));
    }

    private static TempBasal Span(DateTime start, DateTime? end, int offset, TempBasalOrigin origin = TempBasalOrigin.Scheduled) =>
        new() { StartTimestamp = start, EndTimestamp = end, UtcOffset = offset, Origin = origin, Rate = 0.8, LegacyId = "tandem_basal_7_100" };

    [Fact]
    public void A_span_takes_the_start_end_offset_and_origin_its_source_now_reads()
    {
        var stored = Span(Noon, Noon.AddHours(1), -300);

        StoredRedate.Span(stored, Span(Noon.AddHours(-1), Noon.AddMinutes(30), -240, TempBasalOrigin.Algorithm), keepEnd: false)
            .Should().BeTrue();

        stored.Should().Match<TempBasal>(b => b.StartTimestamp == Noon.AddHours(-1) && b.EndTimestamp == Noon.AddMinutes(30)
            && b.UtcOffset == -240 && b.Origin == TempBasalOrigin.Algorithm && b.Rate == 0.8);
    }

    [Fact]
    public void A_span_told_to_keep_its_end_keeps_the_stored_one()
    {
        var stored = Span(Noon, Noon.AddHours(1), -300);

        StoredRedate.Span(stored, Span(Noon.AddHours(-1), Noon.AddMinutes(30), -300), keepEnd: true).Should().BeTrue();

        (stored.StartTimestamp, stored.EndTimestamp).Should().Be((Noon.AddHours(-1), Noon.AddHours(1)));
    }

    [Theory]
    [InlineData(0, 60, -300, false, false)]
    [InlineData(-60, 60, -300, false, true)]
    [InlineData(0, 30, -300, false, true)]
    [InlineData(0, 30, -300, true, false)]
    [InlineData(0, 60, -240, false, true)]
    public void A_span_moves_when_its_start_its_end_or_its_offset_differs(int start, int end, int offset, bool keepEnd, bool moves)
    {
        var stored = Span(Noon, Noon.AddHours(1), -300, TempBasalOrigin.Scheduled);

        StoredRedate.Span(stored, Span(Noon.AddMinutes(start), Noon.AddMinutes(end), offset, TempBasalOrigin.Algorithm), keepEnd)
            .Should().Be(moves);

        stored.Origin.Should().Be(moves ? TempBasalOrigin.Algorithm : TempBasalOrigin.Scheduled);
    }
}
