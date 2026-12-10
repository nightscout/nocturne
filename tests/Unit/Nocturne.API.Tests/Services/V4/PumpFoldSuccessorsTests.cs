using Nocturne.API.Services.V4;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The stored records a fold folds again after a batch: every stored record at the first date after each record
/// of the batch, that is not in the batch, with the record it follows.
/// </summary>
[Trait("Category", "Unit")]
public class PumpFoldSuccessorsTests
{
    private static readonly DateTime T = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryStoredRecordAtTheFirstDateAfter_FollowsTheRecordBeforeIt_InAnyOrderRead(bool reversed)
    {
        var late = Record(10);
        var first = Record(30);
        var second = Record(30);
        V4Models.DeviceEvent[] stored = [Record(0), late, first, second, Record(40)];

        var successors = PumpFoldSuccessors.Of([late], reversed ? stored.Reverse() : stored);

        successors.Should().BeEquivalentTo(new Dictionary<Guid, (V4Models.DeviceEvent, V4Models.DeviceEvent)>
        {
            [first.Id] = (first, late),
            [second.Id] = (second, late),
        });
    }

    [Fact]
    public void ARecordOfTheBatch_IsNoSuccessor_ButAnotherAtItsDateIs()
    {
        var late = Record(10);
        var alsoInBatch = Record(30);
        var stored = Record(30);

        var successors = PumpFoldSuccessors.Of([late, alsoInBatch], [late, alsoInBatch, stored]);

        successors.Keys.Should().Equal(stored.Id);
        successors[stored.Id].Follows.Should().BeSameAs(late);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordsAtOneDate_ComeInIdOrder_InAnyOrderRead(bool reversed)
    {
        var late = Record(10);
        V4Models.DeviceEvent[] atOneDate =
        [
            Record(30, Guid.Parse("00000000-0000-0000-0000-000000000001")),
            Record(30, Guid.Parse("00000000-0000-0000-0000-000000000002")),
            Record(30, Guid.Parse("00000000-0000-0000-0000-000000000003")),
        ];

        var successors = PumpFoldSuccessors.Of([late], [late, .. reversed ? atOneDate.Reverse() : atOneDate]);

        successors.Keys.Should().Equal(atOneDate.Select(r => r.Id));
    }

    [Fact]
    public void ARecordWithNothingStoredAfterIt_HasNoSuccessor() =>
        PumpFoldSuccessors.Of([Record(10)], [Record(0)]).Should().BeEmpty();

    private static V4Models.DeviceEvent Record(int minutes, Guid? id = null) =>
        new() { Id = id ?? Guid.CreateVersion7(), Timestamp = T.AddMinutes(minutes) };
}
