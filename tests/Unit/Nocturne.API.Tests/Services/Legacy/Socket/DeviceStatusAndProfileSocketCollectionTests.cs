using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>Upstream v15.0.9's <c>devicestatus</c> and <c>profile</c> <c>dbAdd</c> dedup.</summary>
[Trait("Category", "Unit")]
public class DeviceStatusAndProfileSocketCollectionTests
{
    private const string At = "2026-12-03T04:00:00.000Z";
    private const string StoredId = "5f0c00000000000000000001";

    private static DocumentProcessingService Processing() =>
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    private static JsonObject Doc(string json) => JsonNode.Parse(json)!.AsObject();

    private static DeviceStatus Status(string createdAt, string? nsClientId = null) => new()
    {
        Id = StoredId,
        CreatedAt = createdAt,
        Device = "openaps://phone",
        ExtensionData = nsClientId is null
            ? null
            : new() { ["NSCLIENT_ID"] = JsonSerializer.SerializeToElement(nsClientId) },
    };

    private static (DeviceStatusSocketCollection Collection, Mock<IDeviceStatusService> Service, List<DeviceStatus> Created)
        DeviceStatuses(params DeviceStatus[] atTheTime)
    {
        var service = new Mock<IDeviceStatusService>();
        var created = new List<DeviceStatus>();
        service
            .Setup(s => s.GetDeviceStatusesAsync(
                It.IsAny<FindQuery>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync(atTheTime);
        service
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> sent, string? _, WriteOrigin _, CancellationToken _) =>
            {
                created.AddRange(sent);
                return new BulkWrite<DeviceStatus>(sent, 0);
            });
        service.Setup(s => s.GetDeviceStatusTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return (new DeviceStatusSocketCollection(service.Object, Processing()), service, created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_status_its_other_send_stored_meanwhile_is_answered_and_one_a_person_deleted_is_stored_anew(bool deleted)
    {
        var status = Doc($$"""{"created_at":"{{At}}","device":"openaps://phone","pump":{"reservoir":100} }""");
        var (collection, service, created) = DeviceStatuses();
        await collection.AddAsync(status, CancellationToken.None);
        var own = created.Single().Id!;
        created.Clear();
        if (deleted)
            service.Setup(s => s.GetDeviceStatusTombstonesAsync(own, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new StoredTombstone("pump_snapshots", Guid.NewGuid(), null, DeletedByUser: true)]);
        else
            service.Setup(s => s.GetDeviceStatusByUploadedIdAsync(own, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeviceStatus { Id = own, CreatedAt = At, Mills = 1_700_000_000_000 });

        var answer = (await collection.AddAsync(status, CancellationToken.None)).Should().ContainSingle().Which;

        answer.Written.Should().Be(deleted);
        created.Select(s => s.Id).Should().HaveCount(deleted ? 1 : 0).And.NotContain(own);
    }

    [Fact]
    public async Task A_status_update_changes_only_the_fields_it_names_and_keeps_the_state_the_wire_form_does_not_carry()
    {
        var stored = Status(At);
        stored.Uploader = new UploaderStatus { Battery = 50 };
        var before = new DeviceStatus
        {
            Id = StoredId,
            CreatedAt = At,
            Device = "openaps://phone",
            Uploader = stored.Uploader,
        };
        var (collection, service, _) = DeviceStatuses();
        DeviceStatus? saved = null;
        service.Setup(s => s.GetDeviceStatusByIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        service
            .Setup(s => s.ReplaceDeviceStatusAsync(StoredId, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DeviceStatus record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, DeviceStatus record, CancellationToken _) => record);

        await collection.ChangeAsync(StoredId, Doc("""{"isCharging":true}"""), [], CancellationToken.None);

        saved.Should().BeEquivalentTo(before, options => options.Excluding(s => s.IsCharging).Excluding(s => s.Mills));
        saved!.IsCharging.Should().BeTrue();
    }

    [Fact]
    public async Task An_unset_of_the_uploader_leaves_the_status_with_no_uploader_block()
    {
        var stored = Status(At);
        stored.Uploader = new UploaderStatus { Battery = 50 };
        var (collection, service, _) = DeviceStatuses();
        DeviceStatus? saved = null;
        service.Setup(s => s.GetDeviceStatusByIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        service
            .Setup(s => s.ReplaceDeviceStatusAsync(StoredId, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DeviceStatus record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, DeviceStatus record, CancellationToken _) => record);

        await collection.ChangeAsync(StoredId, new JsonObject(), ["uploader"], CancellationToken.None);

        saved!.Uploader.Should().BeNull();
    }

    [Fact]
    public async Task An_unset_of_a_profiles_store_leaves_the_store_a_new_profile_holds()
    {
        var stored = new Profile { Id = StoredId, Store = new() { ["Default"] = new ProfileData() } };
        var profiles = new Mock<IProfileProjectionService>();
        var writes = new Mock<IProfileWriteService>();
        Profile? saved = null;
        profiles.Setup(p => p.GetStoredProfileByIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        writes
            .Setup(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Profile record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Profile record, CancellationToken _) => new ProfileUpdate(record, null));

        await new ProfileSocketCollection(profiles.Object, writes.Object, Processing(), TimeProvider.System)
            .ChangeAsync(StoredId, new JsonObject(), ["store"], CancellationToken.None);

        saved!.Store.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_update_the_write_refused_is_answered_false()
    {
        var profiles = new Mock<IProfileProjectionService>();
        var writes = new Mock<IProfileWriteService>();
        profiles.Setup(p => p.GetStoredProfileByIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = StoredId, Store = new() { ["Default"] = new ProfileData() } });
        writes
            .Setup(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProfileUpdate?)null);

        var accepted = await new ProfileSocketCollection(profiles.Object, writes.Object, Processing(), TimeProvider.System)
            .ChangeAsync(StoredId, new JsonObject { ["units"] = "mmol" }, [], CancellationToken.None);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_profile_update_with_nothing_to_write_is_answered_false()
    {
        var profiles = new Mock<IProfileProjectionService>();
        var writes = new Mock<IProfileWriteService>();
        profiles.Setup(p => p.GetStoredProfileByIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = StoredId, Store = new() { ["Default"] = new ProfileData() } });
        writes
            .Setup(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile record, CancellationToken _) => new ProfileUpdate(record, null, NothingToWrite: true));

        var accepted = await new ProfileSocketCollection(profiles.Object, writes.Object, Processing(), TimeProvider.System)
            .ChangeAsync(StoredId, new JsonObject { ["units"] = "mmol" }, [], CancellationToken.None);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_profile_add_of_a_new_one_with_nothing_to_write_answers_nothing_written()
    {
        var (collection, writes) = Profiles();
        writes
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Profile>([], 0));

        var answer = await collection.AddAsync(Doc("""{"defaultProfile":"Default","store":{}}"""), CancellationToken.None);

        answer.Should().BeEmpty();
        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_add_of_a_stored_one_with_nothing_to_write_answers_nothing_written()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2026-12-03T00:00:00.000Z"));
        writes
            .Setup(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile record, CancellationToken _) => new ProfileUpdate(record, null, NothingToWrite: true));

        var answer = await collection.AddAsync(
            Doc("""{"startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default"}"""), CancellationToken.None);

        answer.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_update_merges_into_the_document_as_stored_not_the_registration_a_read_serves_on_it()
    {
        var profiles = new Mock<IProfileProjectionService>();
        var writes = new Mock<IProfileWriteService>();
        Profile? saved = null;
        profiles.Setup(p => p.GetProfileByIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = StoredId, DeviceToken = "fake-token", Store = new() { ["Default"] = new ProfileData() } });
        profiles.Setup(p => p.GetStoredProfileByIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = StoredId, Store = new() { ["Default"] = new ProfileData() } });
        writes
            .Setup(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Profile record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Profile record, CancellationToken _) => new ProfileUpdate(record, null));

        await new ProfileSocketCollection(profiles.Object, writes.Object, Processing(), TimeProvider.System)
            .ChangeAsync(StoredId, new JsonObject { ["units"] = "mmol" }, [], CancellationToken.None);

        saved!.DeviceToken.Should().BeNull("a token copied into the rows would outlive the registration's delete");
    }

    [Fact]
    public async Task A_status_update_gives_a_status_with_no_device_an_empty_one_as_a_write_does()
    {
        var stored = JsonSerializer.Deserialize<DeviceStatus>($$"""{"_id":"{{StoredId}}","created_at":"{{At}}","device":null}""")
            ?? throw new InvalidOperationException("the stored status did not deserialize");
        stored.Device.Should().BeNull("the stored status has no device");
        var (collection, service, _) = DeviceStatuses();
        DeviceStatus? saved = null;
        service.Setup(s => s.GetDeviceStatusByIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        service
            .Setup(s => s.ReplaceDeviceStatusAsync(StoredId, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DeviceStatus record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, DeviceStatus record, CancellationToken _) => record);

        await collection.ChangeAsync(StoredId, Doc("""{"isCharging":true}"""), [], CancellationToken.None);

        saved!.Device.Should().BeEmpty();
    }

    [Fact]
    public async Task A_status_with_an_NSCLIENT_ID_matches_the_stored_one_with_it()
    {
        var (collection, _, created) = DeviceStatuses(Status(At, nsClientId: "other"), Status(At, nsClientId: "n1"));

        var answer = await collection.AddAsync(
            Doc($$"""{"created_at":"{{At}}","device":"openaps://phone","NSCLIENT_ID":"n1"}"""), CancellationToken.None);

        answer.Should().ContainSingle().Which.Should().Match<LegacySocketStored>(stored =>
            !stored.Written && stored.Document["NSCLIENT_ID"]!.GetValue<string>() == "n1");
        created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_status_sent_with_a_null_device_is_stored_with_an_empty_one()
    {
        var (collection, _, created) = DeviceStatuses();

        await collection.AddAsync(Doc($$"""{"created_at":"{{At}}","device":null}"""), CancellationToken.None);

        created.Should().ContainSingle().Which.Device.Should().BeEmpty();
    }

    [Theory]
    [InlineData("other")]
    [InlineData(null)]
    public async Task A_status_with_an_NSCLIENT_ID_no_stored_one_has_is_stored_with_it(string? storedAtTheTime)
    {
        var (collection, _, created) = DeviceStatuses(Status(At, storedAtTheTime));

        var answer = await collection.AddAsync(
            Doc($$"""{"created_at":"{{At}}","device":"openaps://phone","NSCLIENT_ID":"n1"}"""), CancellationToken.None);

        answer.Should().ContainSingle().Which.Document["NSCLIENT_ID"]!.GetValue<string>().Should().Be("n1");
        created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_status_without_an_NSCLIENT_ID_matches_the_one_stored_at_its_created_at()
    {
        var (collection, _, created) = DeviceStatuses(Status("2026-12-03T04:00:00Z"));

        var answer = await collection.AddAsync(Doc($$"""{"created_at":"{{At}}","device":"x"}"""), CancellationToken.None);

        answer.Should().ContainSingle().Which.Written.Should().BeFalse();
        created.Should().BeEmpty();
    }

    [Fact]
    public async Task An_added_status_is_looked_up_by_the_id_of_an_upload()
    {
        var (collection, service, created) = DeviceStatuses();

        await collection.AddAsync(Doc($$"""{"_id":"5e00000000000000000000a1","created_at":"{{At}}","device":"x"}"""), CancellationToken.None);

        created.Should().ContainSingle();
        service.Verify(s => s.GetDeviceStatusByUploadedIdAsync("5e00000000000000000000a1", It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(s => s.GetDeviceStatusByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_status_is_compared_only_with_those_stored_at_its_created_at()
    {
        var (collection, service, _) = DeviceStatuses();

        await collection.AddAsync(Doc($$"""{"created_at":"{{At}}","device":"x"}"""), CancellationToken.None);

        service.Verify(s => s.GetDeviceStatusesAsync(
            It.IsAny<FindQuery>(),
            1000, 0, It.IsAny<CancellationToken>(), false, It.IsAny<ReadSortField>()), Times.Once);
    }

    [Fact]
    public async Task A_status_without_an_NSCLIENT_ID_does_not_match_one_stored_at_another_time()
    {
        var (collection, _, created) = DeviceStatuses(Status("2026-12-03T04:00:01.000Z"));

        await collection.AddAsync(Doc($$"""{"created_at":"{{At}}","device":"x"}"""), CancellationToken.None);

        created.Should().ContainSingle().Which.Device.Should().Be("x");
    }

    private static Profile Profile(string id, string startDate, string? nsClientId = null) => new()
    {
        Id = id,
        StartDate = startDate,
        NsClientId = nsClientId is null ? null : JsonSerializer.SerializeToElement(nsClientId),
    };

    private static (ProfileSocketCollection Collection, Mock<IProfileWriteService> Writes) Profiles(params Profile[] stored)
    {
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetStoredProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        projection
            .Setup(p => p.GetStoredProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => stored.FirstOrDefault(p => p.Id == id));
        var writes = new Mock<IProfileWriteService>();
        writes
            .Setup(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile replaced, CancellationToken _) => new ProfileUpdate(replaced, null));
        writes
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> sent, CancellationToken _) => new BulkWrite<Profile>(sent.ToList(), 0));
        return (new ProfileSocketCollection(projection.Object, writes.Object, Processing(), TimeProvider.System), writes);
    }

    [Fact]
    public async Task A_profile_with_the_NSCLIENT_ID_of_a_stored_one_replaces_it_in_place()
    {
        var (collection, writes) = Profiles(
            Profile("5f0c00000000000000000003", "2026-01-01T00:00:00.000Z"),
            Profile(StoredId, "2025-01-01T00:00:00.000Z", nsClientId: "n1"));

        var answer = await collection.AddAsync(
            Doc("""{"startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default","NSCLIENT_ID":"n1"}"""),
            CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(
            StoredId, It.Is<Profile>(p => p.Id == StoredId), It.IsAny<CancellationToken>()), Times.Once);
        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
        answer.Should().ContainSingle().Which.Should().Match<LegacySocketStored>(stored =>
            stored.Written && stored.Document["_id"]!.GetValue<string>() == StoredId);
    }

    [Fact]
    public async Task A_profile_without_an_NSCLIENT_ID_replaces_the_one_with_its_startDate()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2026-12-03T00:00:00.000Z"));

        await collection.AddAsync(
            Doc("""{"startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default"}"""), CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_that_matches_none_is_stored_with_its_NSCLIENT_ID()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2026-12-03T00:00:00.000Z", nsClientId: "other"));

        var answer = await collection.AddAsync(
            Doc("""{"startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default","NSCLIENT_ID":"n1"}"""),
            CancellationToken.None);

        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Once);
        answer.Should().ContainSingle().Which.Document["NSCLIENT_ID"]!.GetValue<string>().Should().Be("n1");
    }

    [Fact]
    public async Task A_profile_with_an_NSCLIENT_ID_and_no_startDate_replaces_the_stored_one_with_it()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2025-01-01T00:00:00.000Z", nsClientId: "n1"));

        await collection.AddAsync(Doc("""{"defaultProfile":"Default","NSCLIENT_ID":"n1"}"""), CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_without_an_NSCLIENT_ID_replaces_only_the_one_with_its_startDate()
    {
        var (collection, writes) = Profiles(
            Profile("5f0c00000000000000000003", "2025-01-01T00:00:00.000Z"),
            Profile(StoredId, "2026-12-03T00:00:00.000Z"));

        await collection.AddAsync(
            Doc("""{"startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default"}"""), CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
        writes.Verify(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_whose_id_names_a_stored_one_replaces_it_when_nothing_else_matches()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2025-01-01T00:00:00.000Z"));

        var answer = await collection.AddAsync(
            Doc($$"""{"_id":"{{StoredId}}","defaultProfile":"Default"}"""), CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(
            StoredId, It.Is<Profile>(p => p.Id == StoredId), It.IsAny<CancellationToken>()), Times.Once);
        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
        answer.Should().ContainSingle().Which.Should().Match<LegacySocketStored>(stored =>
            stored.Written && stored.Document["_id"]!.GetValue<string>() == StoredId);
    }

    [Fact]
    public async Task A_profile_the_NSCLIENT_ID_or_startDate_matches_is_replaced_before_its_id_is_looked_at()
    {
        const string other = "5f0c00000000000000000009";
        var (collection, writes) = Profiles(
            Profile(StoredId, "2026-12-03T00:00:00.000Z"),
            Profile(other, "2025-01-01T00:00:00.000Z"));

        await collection.AddAsync(
            Doc($$"""{"_id":"{{other}}","startDate":"2026-12-03T00:00:00.000Z","defaultProfile":"Default"}"""),
            CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
        writes.Verify(w => w.UpdateProfileAsync(StoredId, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_whose_stored_id_replace_is_refused_is_answered_with_nothing()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2025-01-01T00:00:00.000Z"));
        writes
            .Setup(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProfileUpdate?)null);

        var answer = await collection.AddAsync(
            Doc($$"""{"_id":"{{StoredId}}","defaultProfile":"Default"}"""), CancellationToken.None);

        answer.Should().BeEmpty();
        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_profile_whose_id_names_none_stored_is_created()
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2025-01-01T00:00:00.000Z"));

        await collection.AddAsync(
            Doc("""{"_id":"5f0c00000000000000000009","defaultProfile":"Default"}"""), CancellationToken.None);

        writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
        writes.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("""{"_id":"5f0c00000000000000000001","isValid":false,"defaultProfile":"Default"}""")]
    [InlineData("""{"startDate":"2025-01-01T00:00:00.000Z","isValid":false,"defaultProfile":"Default"}""")]
    [InlineData("""{"NSCLIENT_ID":"n1","isValid":false,"defaultProfile":"Default"}""")]
    public async Task A_matched_profile_sent_with_isValid_false_is_created_under_the_matched_id_to_delete_it(string json)
    {
        var (collection, writes) = Profiles(Profile(StoredId, "2025-01-01T00:00:00.000Z", nsClientId: "n1"));

        await collection.AddAsync(Doc(json), CancellationToken.None);

        writes.Verify(w => w.CreateProfilesAsync(
            It.Is<IEnumerable<Profile>>(sent => sent.Single().Id == StoredId), It.IsAny<CancellationToken>()), Times.Once);
        writes.Verify(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
