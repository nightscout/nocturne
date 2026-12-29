using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// The sinks of the collections that keep no fingerprint: what each records of an accepted send, and what a delete
/// removes upstream.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutSentIdSinkTests
{
    private const string ObjectId = "65a1b2c3d4e5f60718293a4b";
    private const string Uuid = "0194f6a0-7c1e-7d3a-9b2f-5e4d3c2b1a09";
    private const string UuidUpstream = "0194f6a07c1e7d3a9b2f5e4d";

    private readonly List<SentDocument> _recorded = [];

    private IWriteBackSentIds<T> SentIds<T>(params string[] sent)
    {
        var ids = new Mock<IWriteBackSentIds<T>>();
        ids.Setup(s => s.RecordSentAsync(It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<SentDocument>, CancellationToken>((documents, _) => _recorded.AddRange(documents))
            .Returns(Task.CompletedTask);
        ids.Setup(s => s.GetSentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sent.ToHashSet());
        return ids.Object;
    }

    private static NightscoutDeviceStatusWriteBackSink Statuses(HeldUpstream upstream, IWriteBackSentIds<DeviceStatus> sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), sent, NullLogger<NightscoutDeviceStatusWriteBackSink>.Instance);

    private static NightscoutFoodWriteBackSink Foods(HeldUpstream upstream, IWriteBackSentIds<Food> sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), sent, NullLogger<NightscoutFoodWriteBackSink>.Instance);

    private static NightscoutProfileWriteBackSink Profiles(HeldUpstream upstream, IWriteBackSentIds<Profile> sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), sent, NullLogger<NightscoutProfileWriteBackSink>.Instance);

    [Fact]
    public async Task An_accepted_status_is_recorded_created_or_edited()
    {
        var sink = Statuses(new HeldUpstream(), SentIds<DeviceStatus>());

        await sink.OnCreatedAsync([new DeviceStatus { Id = "a" }, new DeviceStatus { Id = Uuid }, new DeviceStatus()]);
        await sink.OnUpdatedAsync(new DeviceStatus { Id = "b" });

        _recorded.Should().Equal(new SentDocument("a", true), new SentDocument(Uuid, true), new SentDocument("b", true));
    }

    [Theory]
    [InlineData("""{"message":"E11000 duplicate key error"}""", true)]
    [InlineData("""{"message":"no"}""", false)]
    public async Task A_refused_status_is_recorded_only_when_upstream_stores_it_already(string refusal, bool recorded)
    {
        var handler = new RecordingHttpMessageHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(refusal) },
        };
        var upstream = new HeldUpstream();
        var sink = new NightscoutDeviceStatusWriteBackSink(
            new HttpClient(handler), upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), SentIds<DeviceStatus>(),
            NullLogger<NightscoutDeviceStatusWriteBackSink>.Instance);

        await sink.OnCreatedAsync(new DeviceStatus { Id = "a" });

        _recorded.Should().HaveCount(recorded ? 1 : 0);
    }

    [Theory]
    [InlineData(Uuid, false, true)]
    [InlineData(ObjectId, true, true)]
    [InlineData(ObjectId, false, false)]
    [InlineData("65A1B2C3D4E5F60718293A4B", false, false)]
    public async Task A_created_food_is_nocturnes_when_no_other_writer_can_hold_its_document(string id, bool isNewHere, bool nocturnes)
    {
        await Foods(new HeldUpstream(), SentIds<Food>()).OnCreatedAsync(new Food { Id = id, Name = "Oats", IsNewHere = isNewHere });

        _recorded.Should().Equal(new SentDocument(id, nocturnes));
    }

    [Theory]
    [InlineData(Uuid, true)]
    [InlineData(ObjectId, false)]
    public async Task An_edit_under_an_object_id_may_have_replaced_an_original(string id, bool nocturnes)
    {
        await Foods(new HeldUpstream(), SentIds<Food>()).OnUpdatedAsync(new Food { Id = id, Name = "Oats" });
        await Profiles(new HeldUpstream(), SentIds<Profile>()).OnUpdatedAsync(new Profile { Id = id });

        _recorded.Should().Equal(new SentDocument(id, nocturnes), new SentDocument(id, nocturnes));
    }

    [Fact]
    public async Task A_created_profile_is_nocturnes_under_any_id()
    {
        await Profiles(new HeldUpstream(), SentIds<Profile>()).OnCreatedAsync([new Profile { Id = ObjectId }, new Profile { Id = Uuid }]);

        _recorded.Should().Equal(new SentDocument(ObjectId, true), new SentDocument(Uuid, true));
    }

    [Fact]
    public async Task A_refused_food_is_not_recorded()
    {
        await Foods(new HeldUpstream { Refuses = _ => true }, SentIds<Food>()).OnCreatedAsync(new Food { Id = Uuid, Name = "Oats" });

        _recorded.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Uuid, UuidUpstream)]
    [InlineData(ObjectId, ObjectId)]
    public async Task A_delete_names_the_document_by_the_object_id_it_was_sent_under(string sentId, string upstreamId)
    {
        var foods = new HeldUpstream();
        var profiles = new HeldUpstream();

        (await Foods(foods, SentIds<Food>(sentId)).DeletingAsync(["x"], () => Task.FromResult(true), d => d)).Should().BeTrue();
        await Profiles(profiles, SentIds<Profile>(sentId)).DeletingAsync(["x"], () => Task.FromResult(true), d => d);

        foods.Requests.Should().Equal($"DELETE /api/v1/food/{upstreamId}");
        profiles.Requests.Should().Equal($"DELETE /api/v1/profile/{upstreamId}");
    }

    /// <summary>Upstream accepts the first send of the record between the start of the delete and its commit.</summary>
    [Fact]
    public async Task A_delete_removes_what_upstream_accepted_before_it_was_committed()
    {
        HashSet<string> sent = [];
        var (foods, statuses) = (new Mock<IWriteBackSentIds<Food>>(), new Mock<IWriteBackSentIds<DeviceStatus>>());
        foods.Setup(s => s.GetSentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => sent.ToHashSet());
        statuses.Setup(s => s.GetSentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => sent.ToHashSet());
        var upstream = new HeldUpstream { ByIdentifier = $$"""[{"_id":"{{ObjectId}}","identifier":"{{Uuid}}"}]""" };

        await Foods(upstream, foods.Object).DeletingAsync([Uuid], Delete, d => d);
        sent.Clear();
        await Statuses(upstream, statuses.Object).DeletingAsync([Uuid], Delete, d => d);

        upstream.Writes.Should().Equal($"DELETE /api/v1/food/{UuidUpstream}", $"DELETE /api/v1/devicestatus/{ObjectId}");

        Task<bool> Delete()
        {
            sent.Add(Uuid);
            return Task.FromResult(true);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Nothing_is_sent_for_a_document_not_sent_or_not_deleted(bool sent, bool deleted)
    {
        var upstream = new HeldUpstream();

        await Foods(upstream, SentIds<Food>(sent ? [Uuid] : [])).DeletingAsync([Uuid], () => Task.FromResult(deleted), d => d);

        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_sent_while_write_back_is_off()
    {
        var upstream = new HeldUpstream { WriteBackEnabled = false };

        await Foods(upstream, SentIds<Food>(Uuid)).DeletingAsync([Uuid], () => Task.FromResult(true), d => d);
        await Profiles(upstream, SentIds<Profile>()).RemoveAsync([Uuid]);

        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_upstream_refuses_leaves_the_local_one_standing_and_the_next_one_sent()
    {
        var upstream = new HeldUpstream { Refuses = uri => uri.AbsolutePath.EndsWith(ObjectId, StringComparison.Ordinal) };

        (await Foods(upstream, SentIds<Food>(ObjectId)).DeletingAsync([ObjectId], () => Task.FromResult(true), d => d)).Should().BeTrue();
        await Profiles(upstream, SentIds<Profile>()).RemoveAsync([ObjectId, Uuid]);

        upstream.Requests.Should().Equal(
            $"DELETE /api/v1/food/{ObjectId}", $"DELETE /api/v1/profile/{ObjectId}", $"DELETE /api/v1/profile/{UuidUpstream}");
    }

    /// <summary>A copy held by its <c>_id</c> alone is the original an app uploaded there itself.</summary>
    [Fact]
    public async Task A_deleted_status_takes_the_copies_with_its_identifier_and_no_original()
    {
        var upstream = new HeldUpstream
        {
            ById = $$"""[{"_id":"{{ObjectId}}"}]""",
            ByIdentifier = $$"""[{"_id":"75a1b2c3d4e5f60718293a4c","identifier":"{{ObjectId}}"}]""",
        };

        await Statuses(upstream, SentIds<DeviceStatus>(ObjectId)).DeletingAsync([ObjectId], () => Task.FromResult(1), count => count > 0);

        upstream.Writes.Should().Equal("DELETE /api/v1/devicestatus/75a1b2c3d4e5f60718293a4c");
    }

    [Theory]
    [InlineData(Uuid, false, $"DELETE /api/v1/food/{UuidUpstream}")]
    [InlineData(ObjectId, true, $"DELETE /api/v1/food/{ObjectId}")]
    [InlineData(ObjectId, false, null)]
    public async Task A_send_a_delete_overtook_removes_its_document_unless_it_may_be_an_original(string id, bool proven, string? removal)
    {
        var upstream = new HeldUpstream();
        var sink = Foods(upstream, SentIds<Food>(proven ? [id] : []));
        var food = new Food { Id = id, Name = "Oats" };
        await sink.OnUpdatedAsync(food);

        await sink.RemoveAcceptedAsync(food, deletedUpstream: true);

        upstream.Writes.Skip(1).Should().Equal(removal is null ? [] : [removal]);
    }

    /// <summary>The proof is refused for a status that came from upstream, whose edited copy is all that is left there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_status_a_delete_overtook_is_removed_by_its_identifier_once_it_is_proven(bool proven)
    {
        var upstream = new HeldUpstream { ByIdentifier = $$"""[{"_id":"{{ObjectId}}","identifier":"{{Uuid}}"},{"_id":"65a1b2c3d4e5f60718293a4c"}]""" };
        var sink = Statuses(upstream, SentIds<DeviceStatus>(proven ? [Uuid] : []));
        var status = new DeviceStatus { Id = Uuid };
        await sink.OnCreatedAsync([status]);

        await sink.RemoveAcceptedAsync(status, deletedUpstream: false);

        upstream.Writes.Skip(1).Should().Equal(proven ? [$"DELETE /api/v1/devicestatus/{ObjectId}"] : []);
    }

    [Theory]
    [InlineData("own", true, true)]
    [InlineData("own", true, false)]
    [InlineData("own", false, true)]
    [InlineData("original", true, true)]
    [InlineData("original", false, true)]
    [InlineData("original", true, false)]
    [InlineData("none", true, true)]
    public async Task An_entry_or_activity_a_delete_overtook_leaves_only_the_document_another_writer_stored(
        string document, bool identified, bool deletedUpstream)
    {
        SentDocument[] documents = document == "none" ? [] : [new(Uuid, IsNocturnes: document == "own")];
        var upstream = new HeldUpstream
        {
            ByIdentifier = $$"""[{"_id":"{{ObjectId}}"{{(identified ? $",\"identifier\":\"{Uuid}\"" : "")}},"type":"sgv"}]""",
        };
        var entries = new NightscoutEntryWriteBackSink(
            upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Removing<IDecomposedEntryKeys>(),
            NullLogger<NightscoutEntryWriteBackSink>.Instance);
        var activities = new NightscoutActivityWriteBackSink(
            upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Removing<IDecomposedActivityKeys>(),
            NullLogger<NightscoutActivityWriteBackSink>.Instance);
        var (entry, activity) = (new Entry { Id = Uuid, Type = "sgv", Sgv = 100 }, new Activity { Id = Uuid });
        await entries.OnUpdatedAsync(entry);
        await activities.OnUpdatedAsync(activity);
        var before = upstream.Writes.Count;

        await entries.RemoveAcceptedAsync(entry, deletedUpstream);
        await activities.RemoveAcceptedAsync(activity, deletedUpstream);

        upstream.Writes.Skip(before).Should().Equal(
            document == "none" || (document == "own" && !identified) || (document == "original" && !deletedUpstream) ? [] : [$"DELETE /api/v1/entries/{ObjectId}", $"DELETE /api/v1/activity/{ObjectId}"]);

        TKeys Removing<TKeys>() where TKeys : class, IWriteBackSentKeys
        {
            var keys = new Mock<TKeys>();
            keys.Setup(k => k.GetDocumentsOfOvertakenAsync(Uuid, It.IsAny<CancellationToken>())).ReturnsAsync(documents);
            keys.Setup(k => k.RecordRemovalAsync(It.IsAny<string>(), It.IsAny<Func<Task<bool>>>(), It.IsAny<CancellationToken>()))
                .Returns((string _, Func<Task<bool>> remove, CancellationToken _) => remove());
            return keys.Object;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_send_upstream_did_not_accept_leaves_nothing_to_remove(bool refused)
    {
        var upstream = new HeldUpstream { Refuses = _ => refused };
        var sink = Foods(upstream, SentIds<Food>());
        var food = new Food { Id = Uuid, Name = "Oats" };
        if (refused)
            await sink.OnUpdatedAsync(food);
        var sent = upstream.Writes.Count;

        await sink.RemoveAcceptedAsync(food, deletedUpstream: true);

        upstream.Writes.Should().HaveCount(sent);
    }
}
