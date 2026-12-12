using FluentAssertions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>When a written document's remote-control fields count as written, by how it reached the server.</summary>
[Trait("Category", "Unit")]
public class ProfileDecomposerRemoteControlStampTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static Profile Copied(DateTime? srvModified, DateTime? createdAt) => new()
    {
        SrvModified = srvModified is { } modified ? new DateTimeOffset(modified).ToUnixTimeMilliseconds() : null,
        CreatedAt = createdAt?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    [Fact]
    public void AnUploadIsStampedWhenReceived() =>
        ProfileDecomposer.WrittenAt(Copied(Now.AddDays(-3), Now.AddDays(-3)), RemoteControlStamp.Received, Now)
            .Should().Be(Now);

    [Fact]
    public void AnImportIsNotStamped() =>
        ProfileDecomposer.WrittenAt(Copied(Now, Now), RemoteControlStamp.None, Now).Should().BeNull();

    [Fact]
    public void AConnectorsCopyIsStampedWithTheLaterOfItsTimes() =>
        ProfileDecomposer.WrittenAt(Copied(Now.AddHours(-3), Now.AddHours(-1)), RemoteControlStamp.DocumentTime, Now)
            .Should().Be(Now.AddHours(-1));

    [Fact]
    public void AConnectorsCopyDatedAheadOfTheClockIsStampedNow() =>
        ProfileDecomposer.WrittenAt(Copied(Now.AddHours(2), null), RemoteControlStamp.DocumentTime, Now)
            .Should().Be(Now);

    [Fact]
    public void AConnectorsCopyWithNoTimeIsNotStamped() =>
        ProfileDecomposer.WrittenAt(new Profile(), RemoteControlStamp.DocumentTime, Now).Should().BeNull();
}
