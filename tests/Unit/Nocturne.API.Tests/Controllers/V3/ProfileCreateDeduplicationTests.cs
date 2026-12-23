using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 profile create whose identifier names a stored profile is a replace, answered as Nightscout answers a
/// deduplication; one the write refuses, because its user deleted it, is answered as a deduplication.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileCreateDeduplicationTests
{
    private const string Id = "5f1a2b3c4d5e6f7a8b9c0d1e";
    private const string CreatedAt = "2024-09-30T00:00:00.000Z";
    private const long Modified = 1727654500000;

    private readonly Mock<IProfileProjectionService> _projection = new();
    private readonly Mock<IProfileWriteService> _writes = new();
    private readonly Mock<IDocumentProcessingService> _processing = new();
    private readonly List<Profile> _created = [];

    public ProfileCreateDeduplicationTests()
    {
        _writes
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> profiles, CancellationToken _) =>
            {
                var list = profiles.ToList();
                _created.AddRange(list);
                return [.. list];
            });
        _writes
            .Setup(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) => new ProfileUpdate(profile, null));
    }

    private void Stores(long? date = null) =>
        _projection
            .Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = Id, CreatedAt = CreatedAt, DefaultProfile = "Default", SrvModified = Modified, Date = date });

    private ProfileController Controller() =>
        new(_projection.Object, _writes.Object, _processing.Object,
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private void NothingWritten()
    {
        _writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
        _writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_create_of_a_stored_id_replaces_it_and_answers_a_deduplication_with_the_stored_identifier()
    {
        Stores();

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<V3CreateResponse>().Subject;
        response.Status.Should().Be(200);
        response.IsDeduplication.Should().BeTrue();
        response.Identifier.Should().Be(Id);
        response.LastModified.Should().Be(Modified);
        _writes.Verify(w => w.UpdateProfileAsync(Id, It.Is<Profile>(p => p.Id == Id), It.IsAny<CancellationToken>()), Times.Once);
        _created.Should().BeEmpty("a create of a stored id merges no stores");
        _processing.Verify(p => p.PurifyDocument(It.Is<Profile>(d => d.Id == Id)), Times.Once);
    }

    [Fact]
    public async Task A_create_with_an_identifier_and_no_id_names_the_stored_document_by_the_identifier()
    {
        Stores();

        var result = await Controller().CreateProfile(Json($$$"""{"identifier":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<V3CreateResponse>()
            .Which.IsDeduplication.Should().BeTrue();
        _writes.Verify(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_create_of_a_new_id_with_nothing_to_write_answers_400_as_the_PUT_does()
    {
        _writes
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Profile>([], 0));

        var result = await Controller().CreateProfile(Json($$$"""{"identifier":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        var error = result.Should().BeOfType<ObjectResult>().Subject;
        error.StatusCode.Should().Be(400);
        error.Value.Should().BeOfType<V3ErrorResponse>().Which.Description.Should().Be(ProfileUpdate.NothingToWriteMessage);
    }

    [Fact]
    public async Task A_create_with_an_identifier_stores_a_new_document_under_it()
    {
        var result = await Controller().CreateProfile(Json($$$"""{"identifier":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<CreatedAtActionResult>();
        _created.Should().ContainSingle().Which.Id.Should().Be(Id);
    }

    [Fact]
    public async Task A_create_with_an_identifier_and_another_id_is_keyed_on_the_identifier()
    {
        await Controller().CreateProfile(Json($$$"""{"identifier":"{{{Id}}}","_id":"5f1a2b3c4d5e6f7a8b9c0d1f","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        _created.Should().ContainSingle().Which.Id.Should().Be(Id);
    }

    [Fact]
    public async Task A_blank_identifier_leaves_the_id()
    {
        await Controller().CreateProfile(Json($$$"""{"identifier":" ","_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        _created.Should().ContainSingle().Which.Id.Should().Be(Id);
    }

    [Fact]
    public async Task A_create_of_a_stored_id_runs_the_check_a_put_runs()
    {
        Stores(date: 1727654400000);

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","date":1727654460000,"store":{}}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        NothingWritten();
    }

    [Fact]
    public async Task A_create_of_a_stored_id_with_the_date_it_holds_is_replaced()
    {
        Stores(date: 1727654400000);

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","date":1727654400000,"store":{}}"""));

        result.Should().BeOfType<OkObjectResult>();
        _writes.Verify(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_create_of_a_stored_id_without_a_date_is_read_as_a_put_reads_it()
    {
        Stores(date: 1727654400000);

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"2024-09-30T00:01:00.000Z","store":{}}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        NothingWritten();
    }

    [Fact]
    public async Task A_profile_stored_without_a_date_takes_a_first_one_whatever_time_its_row_was_written()
    {
        _projection
            .Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = Id, CreatedAt = "2025-03-01T00:00:00.000Z", DefaultProfile = "Default" });

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_dedup_answers_the_modified_time_of_the_document_it_wrote_without_reading_it_again()
    {
        Stores();
        _writes
            .Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) =>
                new ProfileUpdate(profile, new Profile { Id = Id, CreatedAt = CreatedAt, SrvModified = Modified + 5 }));

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<V3CreateResponse>()
            .Which.LastModified.Should().Be(Modified + 5);
        _projection.Verify(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_dedup_with_nothing_to_write_answers_400()
    {
        Stores();
        _writes
            .Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) => new ProfileUpdate(profile, null, NothingToWrite: true));

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task A_dedup_that_cannot_read_the_document_back_answers_the_stored_modified_time()
    {
        Stores();

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<V3CreateResponse>()
            .Which.LastModified.Should().Be(Modified);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("\"text\"")]
    public async Task A_body_that_holds_no_profile_is_refused(string body)
    {
        var result = await Controller().CreateProfile(Json(body));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        NothingWritten();
    }

    [Fact]
    public async Task A_create_of_a_stored_read_only_document_is_refused()
    {
        _projection
            .Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile
            {
                Id = Id,
                CreatedAt = CreatedAt,
                DefaultProfile = "Default",
                ExtensionData = new() { ["isReadOnly"] = JsonDocument.Parse("true").RootElement.Clone() },
            });

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(422);
        NothingWritten();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_create_the_write_refused_is_answered_as_a_deduplication(bool refused)
    {
        _writes
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> profiles, CancellationToken _) =>
            {
                var list = profiles.ToList();
                _created.AddRange(list);
                return new BulkWrite<Profile>(list, refused ? 1 : 0);
            });

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        _created.Should().ContainSingle();
        if (refused)
        {
            var response = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<V3CreateResponse>().Subject;
            response.IsDeduplication.Should().BeTrue();
            response.Identifier.Should().Be(Id);
        }
        else
        {
            result.Should().BeOfType<CreatedAtActionResult>("a document the write did not refuse is a created one");
        }
    }

    [Fact]
    public async Task A_dedup_that_writes_nothing_is_answered_as_a_put_of_the_same_body_is()
    {
        Stores();
        _writes
            .Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProfileUpdate?)null);
        _projection
            .Setup(p => p.GetProfileTombstonesAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Theory]
    [InlineData("""{"defaultProfile":"Default","store":{}}""", false)]
    [InlineData("""{"_id":"5f1a2b3c4d5e6f7a8b9c0d1e","defaultProfile":"Default","store":{}}""", true)]
    [InlineData("""{"defaultProfile":"Default","created_at":"2024-09-30T00:00:00.000Z","store":{}}""", true)]
    public async Task Only_an_id_that_can_name_a_stored_profile_is_looked_up(string body, bool looksUp)
    {
        await Controller().CreateProfile(Json(body));

        _projection.Verify(
            p => p.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            looksUp ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task A_create_sent_invalid_is_not_a_deduplication()
    {
        Stores();

        await Controller().CreateProfile(Json($$$"""{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","isValid":false,"store":{}}"""));

        _created.Should().ContainSingle().Which.Id.Should().Be(Id);
        _writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_create_of_an_array_stays_a_create()
    {
        Stores();

        var result = await Controller().CreateProfile(Json($$$"""[{"_id":"{{{Id}}}","defaultProfile":"Default","created_at":"{{{CreatedAt}}}","store":{}}]"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
        _writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
