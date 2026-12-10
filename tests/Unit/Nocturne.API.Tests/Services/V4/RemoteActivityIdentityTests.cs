using Nocturne.API.Services.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The Nocturne Remote connector reads a remote's heart rates and sleep sessions both through the
/// activity list and from their own endpoints. A record must come out of either path under one
/// key, or a tenant whose earlier sync took the activity path gets every record twice.
/// </summary>
public class RemoteActivityIdentityTests
{
    private static readonly DateTime Start = new(2026, 1, 3, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AHeartRateStoredThroughAnActivity_KeepsTheRemotesId()
    {
        var remote = new HeartRate { Id = "0199aaaa-bbbb-7ccc-8ddd-000000000001", Timestamp = Start, Bpm = 64 };

        var viaActivity = ActivityDecomposer.MapToHeartRate(ActivityDecomposer.HeartRateToActivity(remote));

        viaActivity.Id.Should().Be(remote.Id);
    }

    [Fact]
    public void ASleepSessionStoredThroughAnActivity_IsKeyedAsTheSharedRuleKeysARemoteSession()
    {
        var remote = new SleepSession
        {
            Id = "0199aaaa-bbbb-7ccc-8ddd-000000000002",
            StartTime = Start,
            EndTime = Start.AddHours(8),
            Source = SleepSource.Oura,
            OriginalId = "oura-night-1",
        };

        var viaActivity = ActivityStateSpanMapper.ToSleepSession(ActivityStateSpanMapper.SleepSessionToActivity(remote));
        var viaEndpoint = new SleepSession { StartTime = remote.StartTime, EndTime = remote.EndTime };
        ActivityRouting.KeySleepSession(viaEndpoint, ActivityRouting.SleepActivityId(remote));

        (viaEndpoint.Id, viaEndpoint.Source, viaEndpoint.OriginalId)
            .Should().Be((viaActivity.Id, viaActivity.Source, viaActivity.OriginalId));
        viaEndpoint.OriginalId.Should().Be(remote.Id, "the activity carries the remote session's id, not its source's");
    }
}
