using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
public class NotificationReadScopesTests
{
    [Fact]
    public void EveryType_HasAKind()
    {
        NotificationReadScopes.KindByType.Keys.Should().BeEquivalentTo(Enum.GetValues<InAppNotificationType>());
        NotificationReadScopes.KindByType.Values.Should().OnlyContain(kind => NotificationReadScopes.Kinds.ContainsKey(kind));
    }

    [Theory]
    [InlineData(Scope.HeartRateRead, "general")]
    [InlineData(Scope.GlucoseRead, "general,alerts,glucose")]
    [InlineData(Scope.FoodRead, "general,meals")]
    [InlineData(Scope.TreatmentsReadWrite, "general,meals")]
    [InlineData(Scope.TherapyRead, "general,therapy")]
    [InlineData(Scope.DeviceNotify, "general,alerts,messages")]
    [InlineData(Scope.FullAccess, "general,alerts,messages,glucose,meals,therapy")]
    public void AScope_ReadsTheKindsOfItsRecords(string scope, string kinds)
    {
        NotificationReadScopes.KindsReadBy(Scope.Normalize([scope])).Should().BeEquivalentTo(kinds.Split(','));
    }

    [Fact]
    public void ANoticeOfAnUnreadBasalProgram_IsReadAsATextAPersonWrote() =>
        NotificationReadScopes.KindOf(InAppNotificationType.ConnectorInsulinUnread.ToWireString())
            .Should().Be(NotificationReadScopes.Messages);

    [Fact]
    public void AnUnknownType_IsNotGeneral()
    {
        NotificationReadScopes.KindOf("something.new").Should().Be(NotificationReadScopes.Messages);
    }
}
