using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// Every entry write <see cref="EntryService"/> takes (a v1 upload, a v3 or socket create, a
/// connector's entries, a migration import) drops the readings <see cref="FutureDatedReadings"/>
/// refuses and stores the rest of the batch. A v1 upload still echoes the refused readings, since a
/// v1 uploader retries a batch whose response is shorter than the upload.
/// </summary>
[Trait("Category", "Unit")]
public class EntryServiceFutureDatedTests
{
    private readonly Mock<IEntryStore> _store = new();
    private readonly Mock<IEntryDecomposer> _decomposer = new();
    private readonly EntryService _sut;
    private List<Entry> _written = [];

    private static readonly DateTimeOffset ServerTime = new(2026, 12, 15, 17, 28, 8, TimeSpan.Zero);
    private static readonly long Now = ServerTime.ToUnixTimeMilliseconds();

    /// <summary>One of the readings a faulty backfill dated 2161 (2161-02-18T20:30:31.776Z).</summary>
    private static Entry Backfilled() =>
        new() { Id = "6b2177a5576f225474e518bf", Sgv = 400, Mills = 6031657831776, Type = "sgv" };

    private static Entry Current() =>
        new() { Id = "6b2177a5576f225474e518c4", Sgv = 120, Mills = Now, Type = "sgv" };

    public EntryServiceFutureDatedTests()
    {
        _decomposer
            .Setup(x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Entry>, WriteOrigin, CancellationToken>((entries, _, _) => _written = [.. entries])
            .ReturnsAsync(new InvalidatingDecomposition<Entry>());
        _store
            .Setup(x => x.CheckDuplicatesAsync(It.IsAny<IReadOnlyList<EntryDuplicateProbe>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<EntryDuplicateProbe> probes, CancellationToken _) =>
                probes.Select(_ => (StoredEntryMatch?)null).ToArray());

        _sut = new EntryService(
            _store.Object, _decomposer.Object, Mock.Of<IEntryCache>(), Mock.Of<IDocumentProcessingService>(),
            new FakeTimeProvider(ServerTime), NullLogger<EntryService>.Instance);
    }

    [Fact]
    public async Task AnUploadStoresOnlyTheReadingsItAccepts_AndEchoesEveryOne()
    {
        var backfilled = Backfilled();
        var current = Current();

        var upload = await _sut.UpsertUploadAsync([backfilled, current], "Trio");

        _written.Should().Equal(current);
        upload.Response.Should().Equal(backfilled, current);
    }

    [Fact]
    public async Task ACreateStoresAndReturnsOnlyTheReadingsItAccepts()
    {
        var current = Current();

        var written = await _sut.CreateEntriesAsync([Backfilled(), current]);

        _written.Should().Equal(current);
        written.Should().Equal(current);
    }

    [Fact]
    public async Task ACreateOfOnlyFarFutureReadingsWritesNothing()
    {
        var written = await _sut.CreateEntriesAsync([Backfilled()]);

        written.Should().BeEmpty();
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AnImportStoresOnlyTheReadingsItAccepts()
    {
        var current = Current();

        await _sut.ImportEntriesAsync([Backfilled(), current]);

        _written.Should().Equal(current);
    }

    [Fact]
    public async Task AReadingDatedAtTheMarginIsStored_AndOneAMillisecondLaterIsNot()
    {
        var atMargin = new Entry
        {
            Id = "6b2177a5576f225474e518c5", Sgv = 140, Type = "sgv",
            Mills = Now + (long)FutureDatedReadings.Margin.TotalMilliseconds,
        };
        var pastMargin = new Entry
        {
            Id = "6b2177a5576f225474e518c6", Sgv = 140, Type = "sgv", Mills = atMargin.Mills + 1,
        };

        await _sut.CreateEntriesAsync([atMargin, pastMargin]);

        _written.Should().Equal(atMargin);
    }
}
