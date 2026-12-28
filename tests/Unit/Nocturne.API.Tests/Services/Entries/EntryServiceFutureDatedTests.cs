using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// Every entry write <see cref="EntryService"/> takes (a v1 upload, a v3 or socket create, a
/// connector's entries, a migration import) drops the readings <see cref="FutureDatedReadings"/>
/// refuses, keeps the cause in the rejected uploads and stores the rest of the batch. An edit is refused whole. A v1 upload still echoes the refused readings, since a
/// v1 uploader retries a batch whose response is shorter than the upload.
/// </summary>
[Trait("Category", "Unit")]
public class EntryServiceFutureDatedTests
{
    private readonly Mock<IEntryStore> _store = new();
    private readonly Mock<IEntryDecomposer> _decomposer = new();
    private readonly Mock<IRejectedUploadRecorder> _rejected = new();
    private readonly List<RefusedUpload> _kept = [];
    private readonly EntryService _sut;
    private List<Entry> _written = [];

    private static readonly DateTimeOffset ServerTime = new(2026, 12, 15, 17, 28, 8, TimeSpan.Zero);
    private static readonly long Now = ServerTime.ToUnixTimeMilliseconds();

    /// <summary>One of the readings a faulty backfill dated 2161 (2161-02-18T20:30:31.776Z).</summary>
    private static Entry Backfilled() =>
        new() { Id = "6b2177a5576f225474e518bf", Sgv = 400, Mills = 6031657831776, Type = "sgv", DataSource = "src", App = "Trio", Device = "G6" };

    private static readonly RefusedUpload FutureDate = new("entry", FutureDatedReadings.Message, "src", "Trio", "G6");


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

        _rejected
            .Setup(r => r.RecordAsync(It.IsAny<IReadOnlyList<RefusedUpload>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<RefusedUpload> refused, CancellationToken _) => _kept.AddRange(refused));

        _sut = new EntryService(
            _store.Object, _decomposer.Object, Mock.Of<IEntryCache>(), Mock.Of<IDocumentProcessingService>(),
            new FakeTimeProvider(ServerTime), NullLogger<EntryService>.Instance, rejected: _rejected.Object);
    }

    [Fact]
    public async Task AnUploadStoresOnlyTheReadingsItAccepts_AndEchoesEveryOne()
    {
        var backfilled = Backfilled();
        var current = Current();

        var upload = await _sut.UpsertUploadAsync([backfilled, current], "Trio");

        _written.Should().Equal(current);
        upload.Response.Should().Equal(backfilled, current);
        backfilled.Refusal.Should().Be(FutureDatedReadings.Message);
        current.Refusal.Should().BeNull();
        _kept.Should().Equal(FutureDate);
    }

    /// <summary>
    /// The shape of a Trio G6 backfill as production received it: two current readings and 400 mg/dL
    /// readings dated 2027 to 2149, in one batch with no ids or device.
    /// </summary>
    [Fact]
    public async Task ATrioBackfillBatchStoresItsCurrentReadings_AndEchoesTheWholeBatchInOrder()
    {
        static Entry Trio(long mills, double sgv, string direction) => new()
        {
            Type = "sgv",
            Sgv = sgv,
            Mills = mills,
            Direction = direction,
            Filtered = sgv,
            Unfiltered = sgv,
            UtcOffset = 0,
        };
        static long At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        var batch = new[]
        {
            Trio(Now - 320_000, 69, "FortyFiveDown"),
            Trio(At("2027-01-24T08:13:39.714Z"), 400, "Flat"),
            Trio(Now - 20_000, 64, "FortyFiveDown"),
            Trio(At("2029-01-26T18:44:07.968Z"), 400, "DoubleDown"),
            Trio(5119372808101, 400, "SingleDown"),
            Trio(5678634083101, 400, "NONE"),
        };

        var upload = await _sut.UpsertUploadAsync(batch, "Trio");

        _written.Should().Equal(batch[0], batch[2]);
        upload.Response.Should().Equal(batch);
    }

    [Fact]
    public async Task ACreateStoresAndReturnsOnlyTheReadingsItAccepts()
    {
        var current = Current();

        var written = await _sut.CreateEntriesAsync([Backfilled(), current]);

        _written.Should().Equal(current);
        written.Should().Equal(current);
        written.Rejected.Should().ContainSingle().Which.Should().Match<BulkWriteRejection<Entry>>(
            r => r.Index == 0 && r.Reason == FutureDatedReadings.Message);
        _kept.Should().Equal(FutureDate);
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

        var result = await _sut.ImportEntriesAsync([Backfilled(), current]);

        _written.Should().Equal(current);
        result.RefusedAlone.Should().Be(1, "an import counts it as failed");
        result.SkippedUnsupported.Should().Be(0, "Nocturne stores readings");
        _kept.Should().Equal(FutureDate);
    }

    [Fact]
    public async Task AFutureDateOfAnUnknownType_IsNotTheCauseItIsLeftOut()
    {
        var unknown = Backfilled();
        unknown.Type = "etc";

        var result = await _sut.ImportEntriesAsync([unknown]);

        _written.Should().Equal([unknown], "the decomposer counts the type it does not store");
        result.RefusedAlone.Should().Be(0);
        _kept.Should().BeEmpty();
    }

    [Fact]
    public async Task AFutureDatedReadingWithATooLongId_IsRefusedOnce()
    {
        var both = Backfilled();
        both.Id = new string('x', 5000);
        var tooLong = Current();
        tooLong.Id = new string('y', 5000);

        var written = await _sut.CreateEntriesAsync([tooLong, both]);

        written.Rejected.Select(r => r.Index).Should().Equal(0, 1);
        written.Rejected[1].Reason.Should().Be(FutureDatedReadings.Message);
        _kept.Should().HaveCount(2);
    }

    [Fact]
    public async Task AReadingDatedAtTheMarginIsStored_AndOneAMillisecondLaterIsNot()
    {
        var atMargin = new Entry
        {
            Id = "6b2177a5576f225474e518c5",
            Sgv = 140,
            Type = "sgv",
            Mills = Now + (long)FutureDatedReadings.Margin.TotalMilliseconds,
        };
        var pastMargin = new Entry
        {
            Id = "6b2177a5576f225474e518c6",
            Sgv = 140,
            Type = "sgv",
            Mills = atMargin.Mills + 1,
        };

        await _sut.CreateEntriesAsync([atMargin, pastMargin]);

        _written.Should().Equal(atMargin);
    }

    private void Stored(long mills) => _store
        .Setup(x => x.GetForEditAsync("6b2177a5576f225474e518c4", It.IsAny<CancellationToken>()))
        .ReturnsAsync(() => new EditedEntry(
            new Entry { Id = "6b2177a5576f225474e518c4", Sgv = 120, Mills = mills, Type = "sgv", DataSource = "src", App = "Trio", Device = "G6" },
            new SensorGlucose { Id = Guid.CreateVersion7() }, Primary: null));

    private Task EditAsync(bool patch, long mills) => patch
        ? _sut.PatchEntryAsync("6b2177a5576f225474e518c4", JsonSerializer.SerializeToElement(new { mills }))
        : _sut.UpdateEntryAsync(
            "6b2177a5576f225474e518c4",
            new Entry { Sgv = 130, Mills = mills, Type = "sgv", DataSource = "src", App = "Trio", Device = "G6" });

    private void ShouldWriteEdits(int times) => _decomposer.Verify(
        x => x.EditAsync(It.IsAny<Entry>(), It.IsAny<IV4Record>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditPastTheMargin_IsRefusedAndListed_AndOneAtItIsWritten(bool patch)
    {
        var margin = Now + (long)FutureDatedReadings.Margin.TotalMilliseconds;
        Stored(Now);

        var edit = () => EditAsync(patch, margin + 1);

        (await edit.Should().ThrowAsync<InputRefusedException>()).WithMessage(FutureDatedReadings.Message);
        ShouldWriteEdits(0);
        _kept.Should().Equal(FutureDate);

        await EditAsync(patch, margin);
        ShouldWriteEdits(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadingStoredPastTheMargin_CanBeEditedAtItsDateOrRedated_ButNotToAnotherSuchDate(bool patch)
    {
        var stored = Backfilled().Mills;
        Stored(stored);

        await EditAsync(patch, stored);
        await EditAsync(patch, Now);
        ShouldWriteEdits(2);

        var edit = () => EditAsync(patch, stored - 1);
        await edit.Should().ThrowAsync<InputRefusedException>();
        ShouldWriteEdits(2);
    }
}
