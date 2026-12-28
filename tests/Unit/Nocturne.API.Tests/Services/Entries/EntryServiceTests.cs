using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.API.Services.Entries;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// Unit tests for EntryService using Store/Cache/EventSink ports
/// </summary>
[Parity("api.entries.test.js")]
public class EntryServiceTests
{
    private readonly Mock<IEntryStore> _store = new();
    private readonly Mock<IEntryDecomposer> _decomposer = new();
    private readonly Mock<IEntryCache> _cache = new();
    private readonly EntryService _sut;

    public EntryServiceTests()
    {
        _decomposer
            .Setup(x => x.EditAsync(It.IsAny<Entry>(), It.IsAny<IV4Record>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult());
        _decomposer
            .Setup(x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvalidatingDecomposition<Entry>());

        _sut = new EntryService(
            _store.Object,
            _decomposer.Object,
            _cache.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            Mock.Of<ILogger<EntryService>>());
    }

    #region Read — Cache Hit

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetEntriesAsync_CacheHit_ReturnsFromCacheWithoutCallingStore()
    {
        // Arrange
        var cachedEntries = new List<Entry>
        {
            new() { Id = "1", Type = "sgv", Sgv = 120, Mills = 1234567890 },
            new() { Id = "2", Type = "sgv", Sgv = 110, Mills = 1234567880 },
        };

        _cache
            .Setup(x => x.GetOrComputeAsync(
                It.IsAny<EntryQuery>(),
                It.IsAny<Func<Task<IReadOnlyList<Entry>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedEntries);

        // Act
        var result = await _sut.GetEntriesAsync(cancellationToken: CancellationToken.None);

        // Assert
        Assert.Equal(2, result.Count());
        _store.Verify(
            x => x.QueryAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
    #endregion

    #region Read — Cache Miss

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetEntriesAsync_CacheMiss_FallsBackToStore()
    {
        // Arrange
        var storeEntries = new List<Entry>
        {
            new() { Id = "1", Type = "sgv", Sgv = 120, Mills = 1234567890 },
        };

        _cache
            .Setup(x => x.GetOrComputeAsync(
                It.IsAny<EntryQuery>(),
                It.IsAny<Func<Task<IReadOnlyList<Entry>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Entry>?)null);

        _store
            .Setup(x => x.QueryAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeEntries);

        // Act
        var result = await _sut.GetEntriesAsync(cancellationToken: CancellationToken.None);

        // Assert
        Assert.Single(result);
        _store.Verify(
            x => x.QueryAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetEntriesAsync_WithParameters_BuildsCorrectQuery()
    {
        // Arrange
        var find = "{\"type\":\"sgv\"}";
        var expectedEntries = new List<Entry>
        {
            new() { Id = "1", Type = "sgv", Sgv = 120, Mills = 1234567890 },
        };

        // Cache delegates to the compute function so store is called
        _cache
            .Setup(x => x.GetOrComputeAsync(
                It.IsAny<EntryQuery>(),
                It.IsAny<Func<Task<IReadOnlyList<Entry>>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<EntryQuery, Func<Task<IReadOnlyList<Entry>>>, CancellationToken>(
                async (query, compute, ct) =>
                {
                    // Verify query was built correctly
                    Assert.Equal(find, query.Find);
                    Assert.Equal(10, query.Count);
                    Assert.Equal(0, query.Skip);
                    return await compute();
                });

        _store
            .Setup(x => x.QueryAsync(
                It.Is<EntryQuery>(q => q.Find == find && q.Count == 10 && q.Skip == 0),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedEntries);

        // Act — use named parameters to target the (find, count, skip) overload
        var result = await _sut.GetEntriesAsync(find: find, count: 10, skip: 0, cancellationToken: CancellationToken.None);

        // Assert
        Assert.Single(result);
    }

    #endregion

    #region GetById — Pure Delegation

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetEntryByIdAsync_WithValidId_DelegatesToStore()
    {
        // Arrange
        var entryId = "60a1b2c3d4e5f6789012345";
        var expectedEntry = new Entry { Id = entryId, Type = "sgv", Sgv = 120, Mills = 1234567890 };

        _store
            .Setup(x => x.GetByIdAsync(entryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedEntry);

        // Act
        var result = await _sut.GetEntryByIdAsync(entryId, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(entryId, result.Id);
        _store.Verify(x => x.GetByIdAsync(entryId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetEntryByIdAsync_WithInvalidId_ReturnsNull()
    {
        // Arrange
        _store
            .Setup(x => x.GetByIdAsync("invalidid", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Entry?)null);

        // Act
        var result = await _sut.GetEntryByIdAsync("invalidid", CancellationToken.None);

        // Assert
        Assert.Null(result);
    }

    #endregion

    #region GetCurrent — Uses Cache

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetCurrentEntryAsync_UsesCacheGetOrComputeCurrentAsync()
    {
        // Arrange
        var expectedEntry = new Entry { Id = "1", Type = "sgv", Sgv = 120, Mills = 1234567890 };

        _cache
            .Setup(x => x.GetOrComputeCurrentAsync(
                It.IsAny<Func<Task<Entry?>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedEntry);

        // Act
        var result = await _sut.GetCurrentEntryAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedEntry.Id, result.Id);
        _cache.Verify(
            x => x.GetOrComputeCurrentAsync(
                It.IsAny<Func<Task<Entry?>>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _store.Verify(x => x.GetCurrentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Cache")]
    public async Task GetCurrentEntryAsync_CacheMiss_FetchesFromStoreViaCacheCompute()
    {
        var stored = new Entry { Id = "db-1", Type = "sgv", Sgv = 120, Mills = 1234567890 };
        _cache
            .Setup(x => x.GetOrComputeCurrentAsync(
                It.IsAny<Func<Task<Entry?>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<Task<Entry?>>, CancellationToken>((compute, _) => compute());
        _store.Setup(x => x.GetCurrentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var result = await _sut.GetCurrentEntryAsync(CancellationToken.None);

        result.Should().BeSameAs(stored);
        _store.Verify(x => x.GetCurrentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetCurrentEntryAsync_ReadsUnderTheClockSkewBound()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var sut = new EntryService(
            _store.Object,
            _decomposer.Object,
            _cache.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now),
            Mock.Of<ILogger<EntryService>>());
        _cache
            .Setup(x => x.GetOrComputeCurrentAsync(It.IsAny<Func<Task<Entry?>>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<Task<Entry?>>, CancellationToken>((compute, _) => compute());

        await sut.GetCurrentEntryAsync(CancellationToken.None);

        _store.Verify(x => x.GetCurrentAsync(now.UtcDateTime.AddMinutes(5), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetCurrentEntryAsync_WithNoEntries_ReturnsNull()
    {
        // Arrange
        _cache
            .Setup(x => x.GetOrComputeCurrentAsync(
                It.IsAny<Func<Task<Entry?>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Entry?)null);

        // Act
        var result = await _sut.GetCurrentEntryAsync(CancellationToken.None);

        // Assert
        Assert.Null(result);
    }

    #endregion

    #region QueryEntriesAsync — Pure Delegation (No Caching)

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task QueryEntriesAsync_PassesTheQueryToTheStore()
    {
        // Arrange
        var type = "sgv";
        var findQuery = "{\"sgv\":{\"$gte\":100}}";
        var dateString = "2022-01-01T12:00:00.000Z";
        var expectedEntries = new List<Entry> { new() { Id = "1" } };

        _store
            .Setup(x => x.QueryAsync(
                It.Is<EntryQuery>(q =>
                    q.Type == type &&
                    q.Find == findQuery &&
                    q.Count == 20 &&
                    q.Skip == 10 &&
                    q.DateString == dateString &&
                    q.ReverseResults == true),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedEntries);

        // Act
        var result = await _sut.QueryEntriesAsync(
            new EntryQuery
            {
                Type = type, Find = findQuery, Count = 20, Skip = 10, DateString = dateString, ReverseResults = true,
            },
            CancellationToken.None);

        // Assert
        Assert.Single(result);
        _cache.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountEntriesAsync_CountsInTheStore()
    {
        _store.Setup(x => x.CountAsync("{\"type\":\"sgv\"}", "sgv", It.IsAny<CancellationToken>())).ReturnsAsync(42L);

        var count = await _sut.CountEntriesAsync("{\"type\":\"sgv\"}", "sgv");

        count.Should().Be(42L);
        _cache.VerifyNoOtherCalls();
    }

    #endregion

    #region Import

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ImportEntriesAsync_DecomposesThePageAsABackfill()
    {
        var page = new[] { new Entry { Id = "a", Type = "sgv", Mills = 1 }, new Entry { Id = "b", Type = "note", Mills = 2 } };
        var decomposed = new InvalidatingDecomposition<Entry> { SkippedUnsupported = 1 };
        _decomposer
            .Setup(x => x.DecomposeBatchAsync(page, WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposed);

        var result = await _sut.ImportEntriesAsync(page);

        result.Should().BeSameAs(decomposed);
    }

    #endregion

    #region Create

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task CreateEntriesAsync_DecomposesBatchToV4()
    {
        // Arrange
        var entries = new List<Entry>
        {
            new() { Id = "abc123", Type = "sgv", Sgv = 120, Mills = 1234567890 },
            new() { Id = "def456", Type = "sgv", Sgv = 110, Mills = 1234567880 },
        };

        // Act
        var result = await _sut.CreateEntriesAsync(entries, cancellationToken: CancellationToken.None);

        // Assert
        Assert.Equal(2, result.Count());
        // The chokepoint fires per-type-batch, so the service decomposes the whole batch once.
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(
                It.Is<IReadOnlyList<Entry>>(b => b.Count == 2),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task CreateEntriesAsync_WhenDecomposerThrows_Propagates()
    {
        // Arrange
        var entries = new List<Entry>
        {
            new() { Id = "abc123", Type = "sgv", Sgv = 120, Mills = 1234567890 },
        };

        _decomposer
            .Setup(x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database error"));

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _sut.CreateEntriesAsync(entries, cancellationToken: CancellationToken.None));

    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    [InlineData("SGV")]
    public async Task CreateEntriesAsync_AcceptsValidEntryTypes(string type)
    {
        // Arrange
        var entries = new List<Entry>
        {
            new() { Id = "abc123", Type = type, Sgv = 120, Mills = 1234567890 },
        };

        // Act
        var result = await _sut.CreateEntriesAsync(entries, cancellationToken: CancellationToken.None);

        // Assert
        Assert.Single(result);
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(
                It.Is<IReadOnlyList<Entry>>(b => b.Count == 1 && b[0].Type == type),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("unknown")]
    [InlineData("foo")]
    [InlineData("")]
    public async Task CreateEntriesAsync_RejectsUnknownEntryTypes(string type)
    {
        // Arrange
        var entries = new List<Entry>
        {
            new() { Id = "abc123", Type = type, Sgv = 120, Mills = 1234567890 },
        };

        // Act
        var result = await _sut.CreateEntriesAsync(entries, cancellationToken: CancellationToken.None);

        // Assert — unknown types are silently filtered out (empty batch never decomposed)
        Assert.Empty(result);
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateEntriesAsync_MixedValidAndInvalid_OnlyDecomposesValid()
    {
        // Arrange
        var entries = new List<Entry>
        {
            new() { Id = "abc123", Type = "sgv", Sgv = 120, Mills = 1234567890 },
            new() { Id = "def456", Type = "unknown", Sgv = 110, Mills = 1234567880 },
            new() { Id = "ghi789", Type = "mbg", Mbg = 100, Mills = 1234567870 },
        };

        // Act
        var result = await _sut.CreateEntriesAsync(entries, cancellationToken: CancellationToken.None);

        // Assert — only the two valid entries reach the batch decompose
        Assert.Equal(2, result.Count());
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(
                It.Is<IReadOnlyList<Entry>>(b => b.Count == 2),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region Update

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task UpdateEntryAsync_WhenSuccessful_Decomposes()
    {
        // Arrange
        var entryId = "60a1b2c3d4e5f6789012345";
        var existingEntry = new Entry { Id = entryId, Type = "sgv", Sgv = 120, Mills = 1234567890 };
        var updatedEntry = new Entry { Id = entryId, Type = "sgv", Sgv = 125, Mills = 1234567890 };

        var stored = new SensorGlucose { Id = Guid.CreateVersion7() };
        _store
            .Setup(x => x.GetForEditAsync(entryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(existingEntry, stored, null));

        // Act
        var result = await _sut.UpdateEntryAsync(entryId, updatedEntry, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(125, result.Sgv);
        // Decomposer performs idempotent upsert via LegacyId; the chokepoint fires the update broadcast.
        _decomposer.Verify(
            x => x.EditAsync(It.Is<Entry>(e => e.Id == entryId && e.Sgv == 125), stored, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task UpdateEntryAsync_WhenNotFound_DoesNotDecompose()
    {
        // Arrange
        var entry = new Entry { Type = "sgv", Sgv = 120, Mills = 1234567890 };

        _store
            .Setup(x => x.GetForEditAsync("invalidid", It.IsAny<CancellationToken>()))
            .ReturnsAsync((EditedEntry?)null);

        // Act
        var result = await _sut.UpdateEntryAsync("invalidid", entry, CancellationToken.None);

        // Assert
        Assert.Null(result);
        _decomposer.Verify(
            x => x.EditAsync(It.IsAny<Entry>(), It.IsAny<IV4Record>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A duplicate group is served under the id of its earliest-arrived member, so an edit naming that
    /// id is written onto the group's primary, and the caller is answered under the id it named.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateEntryAsync_NamingAGroupsIdentity_WritesOntoItsPrimary()
    {
        const string identity = "60a1b2c3d4e5f6789012345a";
        var primary = new SensorGlucose { Id = Guid.CreateVersion7() };
        _store.Setup(x => x.GetForEditAsync(identity, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(new Entry { Id = identity, Type = "sgv", Sgv = 120, Mills = 1234567890 }, new SensorGlucose(), primary));
        var editedReading = CaptureEditedReading();

        var result = await _sut.UpdateEntryAsync(
            identity, new Entry { Id = identity, Type = "sgv", Sgv = 125, Mills = 1234567890 }, CancellationToken.None);

        editedReading().Should().BeSameAs(primary);
        result!.Id.Should().Be(identity);
    }

    /// <summary>A PATCH naming a group's identity is written onto its primary, as a PUT is.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task PatchEntryAsync_NamingAGroupsIdentity_WritesOntoItsPrimary()
    {
        const string identity = "60a1b2c3d4e5f6789012345a";
        var primary = new SensorGlucose { Id = Guid.CreateVersion7() };
        _store.Setup(x => x.GetForEditAsync(identity, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(new Entry { Id = identity, Type = "sgv", Sgv = 120, Mills = 1234567890 }, new SensorGlucose(), primary));
        var editedReading = CaptureEditedReading();

        var result = await _sut.PatchEntryAsync(
            identity, System.Text.Json.JsonDocument.Parse("""{"sgv":125}""").RootElement, CancellationToken.None);

        editedReading().Should().BeSameAs(primary);
        result!.Id.Should().Be(identity);
        result.Sgv.Should().Be(125);
    }

    /// <summary>
    /// An edit naming a group's identity that changes the type moves the named reading alone, so the
    /// decomposer is given that reading, and the group's other copies keep their type.
    /// </summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task An_edit_naming_a_groups_identity_that_changes_the_type_moves_the_named_reading(string edit)
    {
        const string identity = "60a1b2c3d4e5f6789012345a";
        var named = new SensorGlucose { Id = Guid.CreateVersion7() };
        _store.Setup(x => x.GetForEditAsync(identity, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(new Entry { Id = identity, Type = "sgv", Sgv = 120, Mills = 1234567890 }, named, new SensorGlucose()));
        var editedReading = CaptureEditedReading();

        var result = edit == "put"
            ? await _sut.UpdateEntryAsync(identity, new Entry { Id = identity, Type = "mbg", Mbg = 125, Mills = 1234567890 }, CancellationToken.None)
            : await _sut.PatchEntryAsync(
                identity, System.Text.Json.JsonDocument.Parse("""{"type":"mbg","mbg":125}""").RootElement, CancellationToken.None);

        editedReading().Should().BeSameAs(named);
        result!.Id.Should().Be(identity);
        result.Type.Should().Be("mbg");
    }

    /// <summary>The two are one stored value, so the edited sgv wins over an mgdl that repeats the old one.</summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("""{"sgv":120}""")]
    [InlineData("""{"mgdl":120}""")]
    [InlineData("""{"sgv":120,"mgdl":100}""")]
    public async Task PatchEntryAsync_StoresTheEditedSgv(string patch)
    {
        const string id = "60a1b2c3d4e5f6789012345b";
        var stored = new SensorGlucose();
        _store.Setup(x => x.GetForEditAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(new Entry { Id = id, Type = "sgv", Sgv = 100, Mgdl = 100, Mills = 1234567890 }, stored, null));

        await _sut.PatchEntryAsync(id, System.Text.Json.JsonDocument.Parse(patch).RootElement, CancellationToken.None);

        _decomposer.Verify(
            x => x.EditAsync(It.Is<Entry>(e => e.Sgv == 120), stored, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A PATCH sanitizes the text fields it sets as the v1 write sanitizes them, and only those.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task PatchEntryAsync_SanitizesTheTextItSetsAsAV1WriteDoes()
    {
        const string id = "60a1b2c3d4e5f6789012345b";
        const string markup = "<script>alert(1)</script><b>G7</b>";
        _store.Setup(x => x.GetForEditAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(
                new Entry { Id = id, Type = "<i>sgv</i><script>x</script>", Sgv = 120, Mills = 1234567890 }, new SensorGlucose(), null));
        var v1 = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)
            .ProcessEntry(new Entry { Device = markup, Mills = 1234567890 });

        var result = await _sut.PatchEntryAsync(
            id, System.Text.Json.JsonDocument.Parse($$"""{"device":"{{markup}}"}""").RootElement, CancellationToken.None);

        result!.Device.Should().Be(v1.Device).And.Be("<b>G7</b>");
        result.Type.Should().Be("<i>sgv</i><script>x</script>");
    }

    private Func<IV4Record?> CaptureEditedReading()
    {
        IV4Record? edited = null;
        _decomposer
            .Setup(x => x.EditAsync(It.IsAny<Entry>(), It.IsAny<IV4Record>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Entry, IV4Record, WriteOrigin, CancellationToken>((_, stored, _, _) => edited = stored)
            .ReturnsAsync(new DecompositionResult());
        return () => edited;
    }

    #endregion

    #region Delete

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteEntryAsync_DeletesTheStoredEntryTheIdResolvesTo()
    {
        const string servedId = "0199a1b2c3d47e5f8a9b0c1d";
        var stored = new SensorGlucose { Id = Guid.Parse("0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b") };
        _store.Setup(x => x.GetStoredByIdAsync(servedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _decomposer
            .Setup(x => x.DeleteStoredAsync(stored, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var result = await _sut.DeleteEntryAsync(servedId, CancellationToken.None);

        Assert.True(result);
        _decomposer.Verify(
            x => x.DeleteStoredAsync(stored, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteEntryAsync_WhenNotFound_ReturnsFalse()
    {
        var result = await _sut.DeleteEntryAsync("0123456789abcdef01234567", CancellationToken.None);

        Assert.False(result);
        _decomposer.Verify(
            x => x.DeleteStoredAsync(It.IsAny<IV4Record>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region BulkDelete

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteEntriesAsync_DelegatesToTheDecomposer_AndRaisesNoEventItself()
    {
        // Arrange
        var find = "{\"type\":\"sgv\"}";

        _decomposer
            .Setup(x => x.BulkDeleteAsync(find, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5L);

        // Act
        var result = await _sut.DeleteEntriesAsync(find, CancellationToken.None);

        // Assert
        Assert.Equal(5, result);
        _decomposer.Verify(x => x.BulkDeleteAsync(find, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteEntriesAsync_WithNoMatches_RaisesNoEventItself()
    {
        // Arrange
        var find = "{\"type\":\"nonexistent\"}";

        _decomposer
            .Setup(x => x.BulkDeleteAsync(find, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0L);

        // Act
        var result = await _sut.DeleteEntriesAsync(find, CancellationToken.None);

        // Assert
        Assert.Equal(0, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteEntriesAsync_WithNullFind_PassesNullToDecomposer()
    {
        // Arrange
        _decomposer
            .Setup(x => x.BulkDeleteAsync(null, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3L);

        // Act
        var result = await _sut.DeleteEntriesAsync(null, CancellationToken.None);

        // Assert
        Assert.Equal(3, result);
        _decomposer.Verify(x => x.BulkDeleteAsync(null, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region CheckForDuplicate

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckForDuplicateEntryAsync_DelegatesToStore()
    {
        // Arrange
        _store
            .Setup(x => x.CheckDuplicateAsync("dev", "sgv", 1234567890L, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Entry?)null);

        // Act
        var result = await _sut.CheckForDuplicateEntryAsync("dev", "sgv", 1234567890L, CancellationToken.None);

        // Assert
        Assert.Null(result);
        _store.Verify(
            x => x.CheckDuplicateAsync("dev", "sgv", 1234567890L, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckForDuplicateEntryAsync_WithDuplicate_ReturnsDuplicateEntry()
    {
        // Arrange
        var duplicateEntry = new Entry { Id = "dup-id", Device = "dev", Type = "sgv", Sgv = 120, Mills = 1234567830 };

        _store
            .Setup(x => x.CheckDuplicateAsync("dev", "sgv", 1234567890L, It.IsAny<CancellationToken>()))
            .ReturnsAsync(duplicateEntry);

        // Act
        var result = await _sut.CheckForDuplicateEntryAsync("dev", "sgv", 1234567890L, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("dup-id", result.Id);
    }

    #endregion
}
