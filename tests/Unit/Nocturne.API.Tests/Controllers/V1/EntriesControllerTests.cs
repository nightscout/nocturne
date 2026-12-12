using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Extensions;
using Xunit;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Tests.Controllers.V1;

/// <summary>
/// Unit tests for EntriesController
/// </summary>
public class EntriesControllerTests
{
    private readonly Mock<IEntryService> _mockEntryService;
    private readonly Mock<IDocumentProcessingService> _mockDocumentProcessingService;
    private readonly Mock<ILogger<EntriesController>> _mockLogger;
    private readonly EntriesController _controller;
    private List<Entry> _uploaded = [];

    public EntriesControllerTests()
    {
        _mockEntryService = new Mock<IEntryService>();
        StubNothingStored();
        _mockDocumentProcessingService = new Mock<IDocumentProcessingService>();
        _mockLogger = new Mock<ILogger<EntriesController>>();

        _controller = new EntriesController(
            _mockEntryService.Object,
            _mockDocumentProcessingService.Object,
            TimeProvider.System,
            _mockLogger.Object
        );

        // Setup controller context
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext(),
        };
    }

    [Fact]
    public async Task CreateEntries_ProcessesValidEntriesNotRawEntries()
    {
        // Arrange
        var rawEntry = new Entry
        {
            // No ID, no mills, no dateString - these should be set by validation
            Sgv = 120,
            // Type intentionally omitted so controller can default to "sgv"
        };

        var expectedProcessedEntry = new Entry
        {
            Id = "generated-id",
            Mills = 1234567890000,
            DateString = "2023-06-12T10:30:00.000Z",
            Sgv = 120,
            Type = "sgv",
        };

        // Track what gets passed to ProcessDocuments
        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(rawEntry);

        // Assert
        result.Should().NotBeNull();
        var statusCodeResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        statusCodeResult.StatusCode.Should().Be(200);

        // Verify ProcessDocuments was called with validEntries (which have IDs set)
        processedInput.Should().NotBeNull();
        processedInput.Should().HaveCount(1);

        // The entry passed to ProcessDocuments should have:
        // - A generated ID (not null/empty)
        // - Type defaulted to "sgv"
        var entryPassedToProcess = processedInput![0];
        entryPassedToProcess.Id.Should().NotBeNullOrEmpty();
        entryPassedToProcess.Type.Should().Be("sgv");

        // Verify ProcessDocuments was called exactly once
        _mockDocumentProcessingService.Verify(
            x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()),
            Times.Once
        );
    }

    [Fact]
    public async Task CreateEntries_WithMultipleEntries_ProcessesValidatedEntriesWithModifications()
    {
        // Arrange
        var rawEntries = new[]
        {
            new Entry { Sgv = 120 }, // No ID, should get one
            new Entry { Sgv = 0 }, // Invalid - no meaningful data, should be filtered out
            new Entry { Sgv = 150, Mills = 1234567890000 }, // Has mills, should get ID and dateString
        };

        // Track what gets passed to ProcessDocuments
        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(rawEntries);

        // Assert
        result.Should().NotBeNull();

        // Verify ProcessDocuments was called with only valid entries (2 out of 3)
        processedInput.Should().NotBeNull();
        processedInput.Should().HaveCount(2); // Invalid entry should be filtered out

        // All entries passed to ProcessDocuments should have IDs and proper defaults
        processedInput!.All(e => !string.IsNullOrEmpty(e.Id)).Should().BeTrue();
        processedInput.All(e => e.Type == "sgv").Should().BeTrue();

        // The entry with Mills should have DateString set
        var entryWithMills = processedInput.First(e => e.Mills == 1234567890000);
        entryWithMills.DateString.Should().NotBeNullOrEmpty();

        // Verify ProcessDocuments was called exactly once
        _mockDocumentProcessingService.Verify(
            x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()),
            Times.Once
        );
    }

    [Fact]
    public async Task CreateEntries_WithMixedValidAndInvalidEntries_ProcessesOnlyValidOnes()
    {
        // Arrange - Mix of valid and invalid entries
        var mixedEntries = new[]
        {
            new Entry { Sgv = 120 }, // Valid
            new Entry { Type = "cal" }, // Valid - non-sgv type
            new Entry(), // Invalid - sgv type with no value and no timestamp
        };

        // Track what gets passed to ProcessDocuments
        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(mixedEntries);

        // Assert
        result.Should().NotBeNull();

        // Verify ProcessDocuments was called with validated entries (2 valid entries)
        processedInput.Should().NotBeNull();
        processedInput.Should().HaveCount(2);

        // All entries passed to ProcessDocuments should have IDs and proper types
        processedInput!.All(e => !string.IsNullOrEmpty(e.Id)).Should().BeTrue();
        processedInput.First(e => e.Sgv == 120).Type.Should().Be("sgv"); // Default type
        processedInput.First(e => e.Type == "cal").Type.Should().Be("cal"); // Preserved type

        // Verify ProcessDocuments was called exactly once
        _mockDocumentProcessingService.Verify(
            x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()),
            Times.Once
        );
    }

    [Fact]
    public async Task CreateEntries_EnsuresIDsGeneratedBeforeProcessing()
    {
        // Arrange
        var entryWithoutId = new Entry { Sgv = 120 };

        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(entryWithoutId);

        // Assert
        processedInput.Should().NotBeNull();
        processedInput.Should().HaveCount(1);

        // The entry passed to ProcessDocuments should have an ID
        var entry = processedInput![0];
        entry.Id.Should().NotBeNullOrEmpty();

        // The wire coerces a stored id that is not an ObjectId, so only an ObjectId is served as stored.
        MongoObjectId.IsObjectId(entry.Id).Should().BeTrue();
    }

    [Fact]
    public async Task CreateEntries_EnsuresTimestampsSetBeforeProcessing()
    {
        // Arrange
        var entryWithDate = new Entry
        {
            Sgv = 120,
            Date = DateTimeOffset.Parse("2023-06-12T10:30:00.000Z").DateTime,
        };

        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(entryWithDate);

        // Assert
        processedInput.Should().NotBeNull();
        processedInput.Should().HaveCount(1);

        var entry = processedInput![0];

        // Mills should be set from Date
        entry.Mills.Should().NotBe(0);
        entry.Mills.Should().Be(1686565800000);

        // DateString should be set from Mills
        entry.DateString.Should().NotBeNullOrEmpty();
        entry.DateString.Should().Contain("2023-06-12");
    }

    [Fact]
    public async Task CreateEntries_AllDuplicates_EchoesEveryEntryUnderTheStoredIds()
    {
        // v1 uploaders (Loop's NightscoutKit) require one response object per submitted
        // entry; an all-duplicate batch must echo every entry, not return [].
        var submitted = new[]
        {
            new Entry { Sgv = 164, Mills = 1000, Device = "Dexcom G7" },
            new Entry { Sgv = 158, Mills = 2000, Device = "Dexcom G7" },
        };
        var stored1 = new Entry { Id = "stored-1", Sgv = 164, Mills = 1000, Device = "Dexcom G7", Type = "sgv" };
        var stored2 = new Entry { Id = "stored-2", Sgv = 158, Mills = 2000, Device = "Dexcom G7", Type = "sgv" };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubStoredAt((1000L, stored1), (2000L, stored2));

        // Act
        var result = await _controller.CreateEntries(submitted);

        // Assert
        var objectResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(200);

        var body = objectResult
            .Value.Should()
            .BeAssignableTo<IEnumerable<object>>()
            .Subject.Cast<EntryV1Response>()
            .ToList();
        body.Should().HaveCount(2);
        body[0].Id.Should().Be("stored-1");
        body[1].Id.Should().Be("stored-2");
    }

    [Fact]
    public async Task CreateEntries_NamesTheUploaderToTheUpload()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        _controller.ControllerContext.HttpContext.Request.Headers.UserAgent = "Loop/57 CFNetwork Darwin";

        await _controller.CreateEntries(new[] { new Entry { Sgv = 120, Mills = 1000 } });

        _mockEntryService.Verify(
            x => x.UpsertUploadAsync(It.IsAny<IReadOnlyList<Entry>>(), "Loop/57 CFNetwork Darwin", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdateEntry_AcceptsA32HexUuid()
    {
        var generatedId = Guid.CreateVersion7().ToString("N");
        var update = new Entry { Sgv = 123, Mills = 1686565800000 };

        _mockEntryService
            .Setup(x =>
                x.UpdateEntryAsync(
                    generatedId,
                    It.Is<Entry>(entry => entry.Id == generatedId),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync((string _, Entry entry, CancellationToken _) => entry);

        var result = await _controller.UpdateEntry(generatedId, update);

        result.Result.Should().BeOfType<OkObjectResult>();
        _mockEntryService.Verify(
            x =>
                x.UpdateEntryAsync(
                    generatedId,
                    It.Is<Entry>(entry => entry.Id == generatedId),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task DeleteEntry_AcceptsA32HexUuid()
    {
        var generatedId = Guid.CreateVersion7().ToString("N");

        _mockEntryService
            .Setup(x => x.DeleteEntryAsync(generatedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _controller.DeleteEntry(generatedId);

        AssertDeleteStatus(result, 1);
    }

    [Fact]
    public async Task DeleteEntry_UnknownId_AnswersOkWithNoneDeleted()
    {
        const string unknownId = "0123456789abcdef01234567";

        _mockEntryService
            .Setup(x => x.DeleteEntryAsync(unknownId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _controller.DeleteEntry(unknownId);

        AssertDeleteStatus(result, 0);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData("0123456789abcdef0123456")]
    public async Task DeleteEntry_NonIdSpec_AnswersBadRequestWithoutDeleting(string spec)
    {
        var result = await _controller.DeleteEntry(spec);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockEntryService.Verify(
            x => x.DeleteEntryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("?find={}", "{}")]
    [InlineData("?find=%7B%7D", "{}")]
    [InlineData("?find=", null)]
    [InlineData("?token=x", null)]
    [InlineData("?count=5&token=x", null)]
    [InlineData("?find={}&token=x", "{}")]
    [InlineData("?find[]=", null)]
    [InlineData("?find[x]", null)]
    [InlineData("?find%5Bx%5D", null)]
    [InlineData("?xfind[a]=1", null)]
    public async Task BulkDeleteEntries_WithAFindThatHasNoConditions_IsRefusedWithoutDeleting(
        string queryString, string? boundFind)
    {
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString(queryString);

        var result = await _controller.BulkDeleteEntries(boundFind);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockEntryService.Verify(
            x => x.DeleteEntriesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData("?find[type]=sgv", null, "find[type]=sgv")]
    [InlineData("?find%5Btype%5D=sgv&token=x", null, "find%5Btype%5D=sgv&token=x")]
    [InlineData("?find={\"date\":{\"$gte\":1704067200000}}", "{\"date\":{\"$gte\":1704067200000}}", "{\"date\":{\"$gte\":1704067200000}}")]
    public async Task BulkDeleteEntries_WithAFind_DeletesWhatItMatches(
        string queryString, string? boundFind, string expectedFind)
    {
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString(queryString);
        _mockEntryService
            .Setup(x => x.DeleteEntriesAsync(expectedFind, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        var result = await _controller.BulkDeleteEntries(boundFind);

        AssertDeleteStatus(result, 4);
    }

    [Theory]
    [InlineData("sgv", "?find[date][$gte]=1704067200000", "find[date][$gte]=1704067200000&find[type]=sgv")]
    [InlineData("mbg", "?find[date][$gte]=1704067200000&token=x", "find[date][$gte]=1704067200000&token=x&find[type]=mbg")]
    [InlineData("cal", "?find%5Bdate%5D%5B%24lte%5D=1704067200000", "find%5Bdate%5D%5B%24lte%5D=1704067200000&find[type]=cal")]
    [InlineData("sgv", "?find[type]=mbg&find[date][$gte]=1704067200000", "find[date][$gte]=1704067200000&find[type]=sgv")]
    [InlineData("*", "?find[date][$lte]=1704067200000", "find[date][$lte]=1704067200000")]
    [InlineData("*", "?find[type]=mbg&find[date][$lte]=1704067200000", "find[date][$lte]=1704067200000")]
    public async Task DeleteEntry_TypeSpecWithAFind_DeletesThroughTheBulkDeleteWithThePathType(
        string spec, string queryString, string expectedFind)
    {
        var controller = ControllerWithScope(Scope.FullAccess, queryString);
        _mockEntryService
            .Setup(x => x.DeleteEntriesAsync(expectedFind, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        var result = await controller.DeleteEntry(spec);

        AssertDeleteStatus(result, 4);
        _mockEntryService.Verify(
            x => x.DeleteEntryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData("sgv", "")]
    [InlineData("*", "")]
    [InlineData("sgv", "?token=x")]
    [InlineData("sgv", "?find[type]=sgv")]
    [InlineData("*", "?find[type]=sgv")]
    [InlineData("mbg", "?find={}")]
    [InlineData("mbg", "?find[]=")]
    public async Task DeleteEntry_TypeSpecWithNoConditionBesidesTheType_IsRefusedWithoutDeleting(
        string spec, string queryString)
    {
        var controller = ControllerWithScope(Scope.FullAccess, queryString);

        var result = await controller.DeleteEntry(spec);

        var body = JsonSerializer.SerializeToElement(
            result.Should().BeOfType<BadRequestObjectResult>().Subject.Value);
        body.GetProperty("message").GetString().Should().Be("Find query parameter is required for bulk delete");
        _mockEntryService.Verify(
            x => x.DeleteEntriesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("*")]
    public async Task DeleteEntry_TypeSpec_NeedsTheBulkDeleteScope(string spec)
    {
        var controller = ControllerWithScope(Scope.GlucoseReadWrite, "?find[date][$gte]=1704067200000");

        var result = await controller.DeleteEntry(spec);

        result.Should().BeOfType<ForbidResult>();
        _mockEntryService.Verify(
            x => x.DeleteEntriesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    private EntriesController ControllerWithScope(string scope, string queryString)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(queryString);
        httpContext.Items["GrantedScopes"] = Scope.Normalize([scope]);
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return _controller;
    }

    private static void AssertDeleteStatus(ActionResult result, long count)
    {
        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Subject.Value);
        body.GetProperty("acknowledged").GetBoolean().Should().BeTrue();
        body.GetProperty("deletedCount").GetInt64().Should().Be(count);
        body.GetProperty("n").GetInt64().Should().Be(count);
    }

    [Fact]
    public async Task CreateEntries_MixedDuplicateAndNew_EchoesOneResponsePerSubmittedEntry()
    {
        var submitted = new[]
        {
            new Entry { Sgv = 120, Mills = 1000, Device = "Dexcom G7" },
            new Entry { Sgv = 130, Mills = 2000, Device = "Dexcom G7" }, // duplicate of a stored entry
            new Entry { Sgv = 140, Mills = 3000, Device = "Dexcom G7" },
        };
        var storedDuplicate = new Entry { Id = "stored-dup", Sgv = 130, Mills = 2000, Device = "Dexcom G7", Type = "sgv" };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubStoredAt((2000L, storedDuplicate));

        // Act
        var result = await _controller.CreateEntries(submitted);

        // Assert
        var objectResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(200);

        var body = objectResult
            .Value.Should()
            .BeAssignableTo<IEnumerable<object>>()
            .Subject.Cast<EntryV1Response>()
            .ToList();

        // One response object per submitted entry, in submission order; the re-send slot
        // carries the stored entry's _id, not a fresh one.
        body.Should().HaveCount(3);
        body[0].Mills.Should().Be(1000);
        body[1].Id.Should().Be("stored-dup");
        body[2].Mills.Should().Be(3000);
        body[0].Id.Should().NotBeNullOrEmpty();
        body[2].Id.Should().NotBeNullOrEmpty();

        _uploaded.Select(e => e.Mills).Should().Equal(1000, 2000, 3000);
    }

    [Fact]
    public async Task CreateEntries_RefusedEntry_StillEchoesOneResponsePerSubmittedEntry()
    {
        // A batch carrying one unusable reading — a CGM sentinel with no value and no timestamp —
        // must still be echoed in full. A short array reads as a failed upload to NightscoutKit,
        // which re-queues the batch and never uploads anything newer, so the tenant's CGM data
        // stops arriving entirely.
        var submitted = new[]
        {
            new Entry { Sgv = 120, Mills = 1000, Device = "Dexcom G7" },
            new Entry(), // no value, no timestamp, type defaults to sgv
            new Entry { Sgv = 140, Mills = 3000, Device = "Dexcom G7" },
        };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubNothingStored();

        // Act
        var result = await _controller.CreateEntries(submitted);

        // Assert
        var objectResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(200);

        var body = objectResult
            .Value.Should()
            .BeAssignableTo<IEnumerable<object>>()
            .Subject.Cast<EntryV1Response>()
            .ToList();

        // One object per submitted entry, each in its submitted position.
        body.Should().HaveCount(3);
        body[0].Mills.Should().Be(1000);
        body[2].Mills.Should().Be(3000);

        // The refused entry is echoed as a well-formed v1 object — it carries an _id even though
        // nothing was stored, so the uploader can decode the array.
        body[1].Mills.Should().Be(0);
        body[1].Id.Should().NotBeNullOrEmpty();

        // ...but it is not written.
        _uploaded.Select(e => e.Mills).Should().Equal(1000, 3000);
    }

    [Fact]
    public async Task CreateEntries_RefusedAndDuplicate_KeepsEverySubmittedPosition()
    {
        // The two reasons an entry is not written — refused, and already stored — in one batch.
        // Both still occupy their slot in the response.
        var submitted = new[]
        {
            new Entry(), // refused
            new Entry { Sgv = 130, Mills = 2000, Device = "Dexcom G7" }, // already stored
            new Entry { Sgv = 140, Mills = 3000, Device = "Dexcom G7" }, // written
        };
        var storedDuplicate = new Entry { Id = "stored-dup", Sgv = 130, Mills = 2000, Device = "Dexcom G7", Type = "sgv" };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);

        StubStoredAt((2000L, storedDuplicate));

        // Act
        var result = await _controller.CreateEntries(submitted);

        // Assert
        var body = result
            .Result.Should()
            .BeOfType<OkObjectResult>()
            .Subject.Value.Should()
            .BeAssignableTo<IEnumerable<object>>()
            .Subject.Cast<EntryV1Response>()
            .ToList();

        body.Should().HaveCount(3);
        body[0].Mills.Should().Be(0); // refused, echoed
        body[1].Id.Should().Be("stored-dup"); // re-send, echoed under the stored id
        body[2].Mills.Should().Be(3000); // written

        _uploaded.Select(e => e.Mills).Should().Equal(2000, 3000);
    }

    [Fact]
    public async Task CreateEntries_EveryEntryRefused_EchoesEveryEntryWithoutUploading()
    {
        var result = await _controller.CreateEntries(new[] { new Entry(), new Entry() });

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<IEnumerable<object>>().Which.Should().HaveCount(2);
        _mockEntryService.Verify(
            x => x.UpsertUploadAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData("1970-01-01T00:00:00Z")]
    [InlineData("1970-01-01T00:00:00.000Z")]
    [InlineData("1969-12-31T23:59:59Z")]
    [InlineData("not a date")]
    [InlineData("Mon Jun 32 2023 10:30:00 GMT+1000")]
    public async Task CreateEntries_WithOnlyADateStringWithNoUsableTime_IsRefused(string dateString)
    {
        var result = await _controller.CreateEntries(new[] { new Entry { DateString = dateString } });

        AssertNothingStored(result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    public async Task CreateEntries_WithOnlyADateAtOrBeforeTheEpoch_IsRefused(long date)
    {
        var result = await _controller.CreateEntries(new[] { new Entry { DateMills = date } });

        AssertNothingStored(result);
    }

    [Fact]
    public async Task CreateEntries_WithOnlyADateStringAfterTheEpoch_IsStored()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(new[] { new Entry { DateString = "2023-06-12T10:30:00.000Z" } });

        _uploaded.Should().ContainSingle().Which.Mills.Should().Be(1686565800000);
    }

    [Fact]
    public async Task CreateEntries_WithOnlyAJavaScriptDateStringAfterTheEpoch_IsStoredAtItsInstant()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(new[] { new Entry { DateString = "Mon Jun 12 2023 10:30:00 GMT+1000" } });

        _uploaded.Should().ContainSingle().Which.Mills.Should().Be(1686529800000);
    }

    [Fact]
    public async Task CreateEntries_WithADateStringNamingAnOffset_TakesThatOffsetOverTheClients()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(new[]
        {
            new Entry { DateMills = 1780000000000, UtcOffset = -300, DateString = "2026-05-28T22:26:40.000+02:00" },
        });

        _uploaded.Should().ContainSingle().Which.UtcOffset.Should().Be(120);
    }

    [Fact]
    public async Task CreateEntries_WithAClientOffsetAndADateStringNamingNoOffset_KeepsTheClientOffset()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(new[]
        {
            new Entry { DateMills = 1780000000000, UtcOffset = -300, DateString = "2026-05-28T20:26:40.000Z" },
        });

        _uploaded.Should().ContainSingle().Which.UtcOffset.Should().Be(-300);
    }

    private void AssertNothingStored(ActionResult<Entry[]> result)
    {
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<IEnumerable<object>>().Which.Should().HaveCount(1);
        _mockEntryService.Verify(
            x => x.UpsertUploadAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task CreateEntries_RefusedEntry_ReportsTheRefusalAndTheClient()
    {
        // A refusal is invisible in the response by design, so the log line is the only way to
        // find a client sending readings that will never be stored.
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();
        _controller.ControllerContext.HttpContext.Request.Headers.UserAgent = "Loop/57 CFNetwork Darwin";

        await _controller.CreateEntries(new[] { new Entry { Sgv = 120, Mills = 1000 }, new Entry() });

        VerifyInformationLogged("Refused 1 of 2 submitted entries", Times.Once());
        VerifyInformationLogged("Loop/57 CFNetwork Darwin", Times.Once());
    }

    [Fact]
    public async Task CreateEntries_NoEntryRefused_DoesNotReportARefusal()
    {
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(new[] { new Entry { Sgv = 120, Mills = 1000 } });

        VerifyInformationLogged("Refused", Times.Never());
    }

    [Fact]
    public async Task CreateEntries_EmptyTypeWithNoData_IsStillRefused()
    {
        // Derived fields are now filled in before the refusal check, and NormalizeEntry defaults an
        // empty type to "sgv". That must not rescue an entry: HasMeaningfulData accepts a type only
        // when it is neither empty nor "sgv", so both forms have to land the same way.
        await _controller.CreateEntries(new[] { new Entry { Type = "" } });

        _mockEntryService.Verify(
            x => x.UpsertUploadAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task CreateEntries_EmptyArray_AnswersOkWithEmptyArray()
    {
        var result = await _controller.CreateEntries(Array.Empty<Entry>());

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<IEnumerable<object>>().Which.Should().BeEmpty();
        _mockEntryService.Verify(
            x => x.UpsertUploadAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task CreateEntries_JsonBatchWithStringTrend_ReadsEveryTrendAsANumber()
    {
        var body = JsonDocument.Parse("""
            [
                {"type": "sgv", "sgv": 120, "trend": "Flat", "direction": "NONE", "date": 1760000000000},
                {"type": "sgv", "sgv": 125, "trend": 3, "direction": "FortyFiveUp", "date": 1760000300000}
            ]
            """).RootElement;

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();
        await _controller.CreateEntries(body);

        _uploaded.Select(e => e.Trend).Should().Equal(4, 3);
    }

    private void VerifyInformationLogged(string fragment, Times times) =>
        _mockLogger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v!.ToString()!.Contains(fragment)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    [Theory]
    [InlineData("""{"_id":"6ab400000000000000000001","id":"B5E5A1C2-0000-4000-8000-000000000001","sgv":120,"date":1700000000000}""")]
    [InlineData("""{"id":"B5E5A1C2-0000-4000-8000-000000000001","_id":"6ab400000000000000000001","sgv":120,"date":1700000000000}""")]
    public async Task CreateEntries_UploaderLowercaseId_DoesNotReplaceObjectId(string body)
    {
        List<Entry>? processedInput = null;
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Entry>>()))
            .Callback<IEnumerable<Entry>>(entries => processedInput = entries.ToList())
            .Returns<IEnumerable<Entry>>(entries => entries);
        StubNothingStored();

        await _controller.CreateEntries(JsonDocument.Parse(body).RootElement.Clone());

        var entry = processedInput.Should().ContainSingle().Subject;
        entry.Id.Should().Be("6ab400000000000000000001");
        entry.AdditionalProperties!["id"].ToString().Should().Be("B5E5A1C2-0000-4000-8000-000000000001");
    }

    private void StubNothingStored() => StubStoredAt();

    /// <summary>
    /// The upload reports the given entries as already stored: it echoes each stored entry in place
    /// of the entry submitted at its <see cref="Entry.Mills"/>, and moved no glucose for it. Every
    /// other entry is echoed as processed and counts as new glucose. What the upload received is in
    /// <see cref="_uploaded"/>.
    /// </summary>
    private void StubStoredAt(params (long Mills, Entry Stored)[] stored)
    {
        var byMills = stored.ToDictionary(x => x.Mills, x => x.Stored);
        _mockEntryService
            .Setup(x => x.UpsertUploadAsync(
                It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Entry>, string?, CancellationToken>((processed, _, _) => _uploaded = [.. processed])
            .ReturnsAsync((IReadOnlyList<Entry> processed, string? _, CancellationToken _) =>
                new EntryUploadResult(processed.Select(e => byMills.GetValueOrDefault(e.Mills) ?? e).ToList()));
    }
}
