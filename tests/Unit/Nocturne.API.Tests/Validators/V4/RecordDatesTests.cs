using FluentAssertions;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

[Trait("Category", "Unit")]
public class RecordDatesTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long NowMills = new DateTimeOffset(Now).ToUnixTimeMilliseconds();

    public static TheoryData<long> NoDate => [long.MaxValue, long.MinValue, 253_402_300_799_000];

    [Theory]
    [MemberData(nameof(NoDate))]
    public void A_state_span_refuses_a_start_or_an_end_outside_the_calendar(long mills)
    {
        var create = new CreateStateSpanRequestValidator();
        create.Validate(new CreateStateSpanRequest { StartMills = mills }).Errors.Should().ContainSingle(e => e.PropertyName == "StartMills");
        create.Validate(new CreateStateSpanRequest { StartMills = NowMills, EndMills = mills }).Errors.Should().ContainSingle(e => e.PropertyName == "EndMills");
        create.Validate(new CreateStateSpanRequest { StartMills = NowMills, EndMills = NowMills + 1 }).IsValid.Should().BeTrue();

        var update = new UpdateStateSpanRequestValidator();
        update.Validate(new UpdateStateSpanRequest { StartMills = mills, EndMills = mills }).Errors.Should().HaveCount(2);
        update.Validate(new UpdateStateSpanRequest()).IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_record_refuses_a_timestamp_outside_the_calendar()
    {
        var at = new DateTimeOffset(9999, 12, 31, 23, 59, 0, TimeSpan.Zero);

        new CreateTempBasalRequestValidator().Validate(new CreateTempBasalRequest { Timestamp = at, Rate = 1, DurationMinutes = 60 })
            .Errors.Should().ContainSingle(e => e.PropertyName == "Timestamp");
    }

    [Theory]
    [InlineData(long.MaxValue, false)]
    [InlineData(-1L, false)]
    [InlineData(6L * 60 * 60 * 1000, true)]
    [InlineData(null, true)]
    public void A_sleep_session_takes_a_latency_of_at_most_a_day(long? latency, bool valid)
    {
        var session = new SleepSession { StartTime = Now, EndTime = Now.AddHours(8), SleepLatencyMs = latency };

        new SleepSessionValidator().Validate(session).IsValid.Should().Be(valid);
    }
}
