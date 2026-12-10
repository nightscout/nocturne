using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

[Trait("Category", "Unit")]
public class StoreRefusalRetryTests
{
    private const string TooLong = "22001";
    private const string NotNull = "23502";

    private static DbUpdateException Refusal(string sqlState = TooLong) =>
        new("refused", new PostgresException("refused", "ERROR", "ERROR", sqlState));

    [Fact]
    public async Task ABatchTheStoreAccepts_IsWrittenOnce()
    {
        List<int[]> writes = [];

        var results = await StoreRefusal.WriteEachRefusedAloneAsync<int, string>(
            [1, 2, 3], batch => { writes.Add([.. batch]); return Task.FromResult("done"); }, (_, _) => Assert.Fail("rejected"));

        writes.Select(w => string.Join(",", w)).Should().Equal("1,2,3");
        results.Should().Equal("done");
    }

    [Fact]
    public async Task ARefusedBatch_IsWrittenAgainOneRecordAtATime_AndEachRecordRefusedIsRejected()
    {
        List<int[]> writes = [];
        List<(int Record, DbUpdateException Refusal)> rejected = [];

        var results = await StoreRefusal.WriteEachRefusedAloneAsync<int, int[]>(
            [1, 2, 3],
            batch =>
            {
                writes.Add([.. batch]);
                return batch.Contains(2) ? Task.FromException<int[]>(Refusal()) : Task.FromResult(batch.ToArray());
            },
            (record, refusal) => rejected.Add((record, refusal)));

        writes.Select(w => string.Join(",", w)).Should().Equal("1,2,3", "1", "2", "3");
        rejected.Select(r => r.Record).Should().Equal(2);
        StoreRefusal.ReasonFor(rejected[0].Refusal).Should().NotBeNull();
        results.Select(r => string.Join(",", r)).Should().Equal("1", "3");
    }

    [Fact]
    public async Task ALoneRecordRefused_IsRejectedWithoutASecondWrite()
    {
        var writes = 0;
        List<int> rejected = [];

        var results = await StoreRefusal.WriteEachRefusedAloneAsync<int, int>(
            [7], _ => { writes++; return Task.FromException<int>(Refusal()); }, (record, _) => rejected.Add(record));

        writes.Should().Be(1);
        rejected.Should().Equal(7);
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task EveryRecordRefusedOnItsOwn_IsRejectedOnce_AfterTheBatchWriteAndOneWriteEach()
    {
        var writes = 0;
        List<int> rejected = [];

        await StoreRefusal.WriteEachRefusedAloneAsync<int>(
            [1, 2],
            _ => { writes++; return Task.FromException(Refusal()); },
            (record, _) => rejected.Add(record));

        writes.Should().Be(3);
        rejected.Should().Equal(1, 2);
    }

    [Fact]
    public async Task WithNoRejectAction_ARefusalFailsTheWrite_AndNothingIsRetried()
    {
        var writes = 0;

        var act = () => StoreRefusal.WriteEachRefusedAloneAsync<int, int>(
            [1, 2], _ => { writes++; return Task.FromException<int>(Refusal()); }, null);

        await act.Should().ThrowAsync<DbUpdateException>();
        writes.Should().Be(1);
    }

    [Theory]
    [InlineData(NotNull)]
    [InlineData("22P02")]
    public async Task AFailureThatIsNotARefusal_PropagatesWithNoRetryAndNoRejection(string sqlState)
    {
        var writes = 0;
        List<int> rejected = [];

        var act = () => StoreRefusal.WriteEachRefusedAloneAsync<int, int>(
            [1, 2], _ => { writes++; return Task.FromException<int>(Refusal(sqlState)); }, (record, _) => rejected.Add(record));

        await act.Should().ThrowAsync<DbUpdateException>();
        writes.Should().Be(1);
        rejected.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailureWhileWritingOneAtATime_PropagatesAndKeepsNothingFromAfterIt()
    {
        List<int> attempted = [];

        var act = () => StoreRefusal.WriteEachRefusedAloneAsync<int, int>(
            [1, 2, 3],
            batch =>
            {
                attempted.AddRange(batch);
                if (batch.Count > 1)
                    return Task.FromException<int>(Refusal());
                return batch[0] == 2 ? Task.FromException<int>(Refusal(NotNull)) : Task.FromResult(batch[0]);
            },
            (_, _) => { });

        await act.Should().ThrowAsync<DbUpdateException>();
        attempted.Should().Equal(1, 2, 3, 1, 2);
    }
}
