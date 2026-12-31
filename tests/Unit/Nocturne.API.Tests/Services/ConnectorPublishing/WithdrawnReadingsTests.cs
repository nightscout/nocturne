using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class WithdrawnReadingsTests
{
    private static readonly string[] Asked = ["sent", "never-sent"];

    private readonly List<string> _calls = [];
    private readonly Mock<IDecomposedEntryKeys> _keys = new();
    private readonly Mock<IUpstreamDeletion<Entry>> _upstream = new();

    public WithdrawnReadingsTests()
    {
        _keys.Setup(k => k.GetSentIdsOfDeletedAsync("pump", Asked, It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("read")).ReturnsAsync(["sent"]);
        _upstream.Setup(u => u.RemoveAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<string> ids, CancellationToken _) => _calls.Add($"remove {string.Join(",", ids)}"))
            .Returns(Task.CompletedTask);
    }

    private Task<int> DeletingAsync(Exception? failure = null, bool installed = true) =>
        new WithdrawnReadings(_keys.Object, NullLogger<WithdrawnReadings>.Instance, installed ? _upstream.Object : null)
            .DeletingAsync("pump", Asked, () =>
            {
                _calls.Add("delete");
                return failure is null ? Task.FromResult(2) : throw failure;
            });

    [Fact]
    public async Task TheDocumentsOfDeletedReadings_AreRemovedAfterTheDelete()
    {
        (await DeletingAsync()).Should().Be(2);

        _calls.Should().Equal("delete", "read", "remove sent");
    }

    /// <summary>The first send of a reading is under way, so nothing says yet that Nightscout holds it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASendUnderWay_IsToldOfEveryReadingTheDeleteNamed_BeforeTheSentOnesAreRead(bool fails)
    {
        var served = new ServedDocumentsDouble();
        var send = served.OfARequest();
        var told = 0;
        _keys.Setup(k => k.GetSentIdsOfDeletedAsync("pump", Asked, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await send.CorrectAsync(typeof(Entry), Asked, (_, now) =>
            {
                now.Should().BeNull();
                told++;
                return Task.CompletedTask;
            });
            return [];
        });
        var withdrawn = new WithdrawnReadings(_keys.Object, NullLogger<WithdrawnReadings>.Instance, _upstream.Object, served.OfARequest());

        var delete = () => withdrawn.DeletingAsync("pump", Asked, () => fails ? throw new InvalidOperationException() : Task.FromResult(2));

        if (fails)
            await delete.Should().ThrowAsync<InvalidOperationException>();
        else
            await delete();
        told.Should().Be(2);
    }

    [Fact]
    public async Task ADeleteThatFailsPartWay_StillRemovesTheDocumentsOfWhatItDeleted()
    {
        await FluentActions.Awaiting(() => DeletingAsync(new InvalidOperationException("second table"))).Should().ThrowAsync<InvalidOperationException>();

        _calls.Should().Equal("delete", "read", "remove sent");
    }

    [Fact]
    public async Task AFailedRead_LeavesTheDocuments_AndTheDeleteStands()
    {
        _keys.Setup(k => k.GetSentIdsOfDeletedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateException("lost"));

        (await DeletingAsync()).Should().Be(2);

        _calls.Should().Equal("delete");
    }

    [Fact]
    public async Task WithoutAWriteBackConnector_NothingIsRead()
    {
        (await DeletingAsync(installed: false)).Should().Be(2);

        _calls.Should().Equal("delete");
    }
}
