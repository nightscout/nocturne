using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Models;

[Trait("Category", "Unit")]
public class UnreadRecordLogTests
{
    private static readonly DateTime At = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);

    private static UnreadRecord Dose(string key) => new(UnreadRecordKind.Insulin, key, At);

    private static UnreadRecordLog Log(params (string Key, UnreadRecordKind Kind)[] standing) =>
        new(standing.ToDictionary(r => r.Key, r => r.Kind));

    [Fact]
    public void ARecordMetTwiceIsLeftOutOnce()
    {
        var log = Log();

        log.AddLeftOut(Dose("a"));
        log.AddLeftOut(Dose("a"));

        log.LeftOut.Should().Equal(Dose("a"));
    }

    [Fact]
    public void ARecordReadByASecondPassIsNoLongerLeftOut()
    {
        var log = Log();
        log.AddLeftOut(Dose("a"));

        log.AddRead("a");

        log.LeftOut.Should().BeEmpty();
    }

    [Fact]
    public void ARecordLeftOutByASecondPassIsNotRead()
    {
        var log = Log(("a", UnreadRecordKind.Insulin));
        log.AddRead("a");

        log.AddLeftOut(Dose("a"));

        log.Read.Should().BeEmpty();
        log.LeftOut.Should().Equal(Dose("a"));
    }

    [Fact]
    public void OnlyAStandingRecordIsRememberedAsRead()
    {
        var log = Log(("standing", UnreadRecordKind.Insulin));

        log.AddRead("standing");
        log.AddRead("other");

        log.Read.Should().Equal("standing");
    }

    [Fact]
    public void OfOneAnswerARecordUnderTheKeyOfAnUnreadableOneDoesNotEndIt()
    {
        var log = Log(("a", UnreadRecordKind.Insulin));

        log.Take(UnreadRecordKind.Insulin, [new("a", At, IsUnread: true), new("a", null, IsUnread: false)]).Should().Be(1);

        log.LeftOut.Should().Equal(Dose("a"));
        log.Read.Should().BeEmpty();
    }

    [Fact]
    public void ReadingAllOfAKindEndsWhatWasNotLeftOutAgain_AndNoOtherKind()
    {
        var log = Log(
            ("gone", UnreadRecordKind.BasalProgram), ("again", UnreadRecordKind.BasalProgram), ("dose", UnreadRecordKind.Insulin));
        log.AddLeftOut(new UnreadRecord(UnreadRecordKind.BasalProgram, "again", At));

        log.AddReadAll(UnreadRecordKind.BasalProgram);

        log.Read.Should().Equal("gone");
    }

    [Fact]
    public void ReadingAllOfAKindLeavesWhatTheSourceStillHolds()
    {
        var log = Log(("gone", UnreadRecordKind.Record), ("held", UnreadRecordKind.Record));

        log.AddReadAll(UnreadRecordKind.Record, new HashSet<string> { "held" });

        log.Read.Should().Equal("gone");
    }

    [Theory]
    [InlineData("short", "bolus:short")]
    [InlineData("day\u0000", null)]
    [InlineData("Früh", null)]
    public void AKeyStaysReadableOnlyWhenItsColumnTakesItAsItIs(string part, string? expected)
    {
        var key = UnreadRecord.KeyOf("bolus", part);

        if (expected is null)
            key.Should().MatchRegex("^[0-9a-f]{64}$");
        else
            key.Should().Be(expected);
    }

    [Fact]
    public void ALongKeyFitsAndStillTellsTwoRecordsApart()
    {
        var one = UnreadRecord.KeyOf("bolus", new string('x', 500) + "1");
        var other = UnreadRecord.KeyOf("bolus", new string('x', 500) + "2");

        one.Length.Should().BeLessThanOrEqualTo(UnreadRecord.KeyMaxLength);
        one.Should().NotBe(other);
    }

    [Fact]
    public void ARecordIsRedatedOnce_AndOnlyWhileItIsLeftOut()
    {
        var log = new UnreadRecordLog();
        log.AddLeftOut(new UnreadRecord(UnreadRecordKind.Insulin, "moved", null));
        log.AddLeftOut(new UnreadRecord(UnreadRecordKind.Insulin, "stays", null));

        log.AddRedated("moved");
        log.AddRedated("read whole");
        // The run signs in again and reads the same answer.
        log.AddLeftOut(new UnreadRecord(UnreadRecordKind.Insulin, "moved", null));
        log.AddRedated("moved");

        log.Redated.Select(record => record.Key).Should().Equal("moved");
        log.LeftOut.Should().HaveCount(2);

        log.AddRead("moved");
        log.Redated.Should().BeEmpty();
    }
}
