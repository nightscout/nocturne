using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

[Trait("Category", "Unit")]
public class ActivityStateSpanMapperSleepTests
{
    private static readonly DateTime Night = new(2026, 6, 15, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ToSleepSession_keys_the_session_by_the_activity_id_under_the_activity_source()
    {
        var activity = new Activity
        {
            Id = "activity-1",
            Type = "nap",
            Mills = new DateTimeOffset(Night).ToUnixTimeMilliseconds(),
            Duration = 45,
        };

        var session = ActivityStateSpanMapper.ToSleepSession(activity);

        session.Id.Should().BeNull();
        session.Source.Should().Be(ActivityRouting.SleepSessionSource);
        session.OriginalId.Should().Be("activity-1");
        session.Type.Should().Be(SleepSessionType.Nap);
        session.EndTime.Should().Be(Night.AddMinutes(45));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(-5d)]
    public void ToSleepSession_gives_a_new_night_without_a_length_eight_hours(double? duration)
    {
        var session = ActivityStateSpanMapper.ToSleepSession(
            new Activity { Type = "sleep", Mills = new DateTimeOffset(Night).ToUnixTimeMilliseconds(), Duration = duration });

        (session.EndTime, session.DurationMs, session.SentWithoutLength).Should().Be((Night.AddHours(8), 8 * 3_600_000, true));
    }

    [Fact]
    public void SleepMetadataKeys_are_the_keys_an_activity_with_every_field_gives_a_night()
    {
        var activity = new Activity { Mills = new DateTimeOffset(Night).ToUnixTimeMilliseconds() };
        foreach (var property in typeof(Activity).GetProperties().Where(p => p.PropertyType == typeof(string) && p.SetMethod is not null))
            property.SetValue(activity, "2026-06-15T22:00:00.000Z");

        ActivityStateSpanMapper.ToSleepSession(activity).Metadata!.Keys
            .Should().BeEquivalentTo(ActivityStateSpanMapper.SleepMetadataKeys);
    }

    [Fact]
    public void ToSleepSession_rejects_a_null_activity()
    {
        var act = () => ActivityStateSpanMapper.ToSleepSession(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SleepSessionToActivity_names_the_activity_by_the_session_id_else_its_original_id()
    {
        var session = new SleepSession { Id = "session-id", OriginalId = "original-id", StartTime = Night, EndTime = Night.AddHours(8) };

        ActivityStateSpanMapper.SleepSessionToActivity(session).Id.Should().Be("session-id");

        session.Id = null;
        ActivityStateSpanMapper.SleepSessionToActivity(session).Id.Should().Be("original-id");
    }

    [Fact]
    public void SleepSessionToActivity_CreatedAt_IsTheStartOfTheSession()
    {
        var session = new SleepSession { StartTime = Night, EndTime = Night.AddHours(8), CreatedAt = Night.AddDays(3) };

        ActivityStateSpanMapper.SleepSessionToActivity(session).CreatedAt.Should().Be("2026-06-15T22:00:00.000Z");
    }
}
