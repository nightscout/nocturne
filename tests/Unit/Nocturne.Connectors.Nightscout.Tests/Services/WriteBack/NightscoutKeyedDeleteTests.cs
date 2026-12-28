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
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>A delete runs whatever upstream does, and removes the copies of what upstream had accepted.</summary>
[Trait("Category", "Unit")]
public class NightscoutKeyedDeleteTests
{
    private const string Id = "65a1b2c3d4e5f60718293a4b";
    private const string OtherId = "65a1b2c3d4e5f60718293a4c";

    private readonly ListLogger<NightscoutActivityWriteBackSink> _logger = new();
    private static readonly Guid Row = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f");

    private readonly List<string> _steps = [];

    private static SentDocument[] Own(params string[] ids) => [.. ids.Select(id => new SentDocument(id, IsNocturnes: true))];

    private NightscoutActivityWriteBackSink Activities(HeldUpstream upstream, params string[] sent) => Activities(upstream, Own(sent));

    private NightscoutActivityWriteBackSink Activities(HeldUpstream upstream, SentDocument[] sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Keys<IDecomposedActivityKeys>(upstream, sent), _logger);

    private NightscoutEntryWriteBackSink Entries(HeldUpstream upstream, params string[] sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Keys<IDecomposedEntryKeys>(upstream, Own(sent)),
        NullLogger<NightscoutEntryWriteBackSink>.Instance);

    private T Keys<T>(HeldUpstream upstream, SentDocument[] sent) where T : class, IWriteBackSentKeys =>
        upstream.Record<T>(keys =>
        {
            keys.Setup(k => k.GetRowsOfDeleteAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .Callback(() => _steps.Add("found"))
                .ReturnsAsync(new Dictionary<Guid, string> { [Row] = "legacy" });
            keys.Setup(k => k.GetSentDocumentsOfDeletedAsync(It.Is<IReadOnlyCollection<Guid>>(rows => rows.Single() == Row), It.IsAny<CancellationToken>()))
                .Callback(() => _steps.Add("asked"))
                .ReturnsAsync(sent);
        });

    private Task<bool> Delete(HeldUpstream upstream, bool found = true)
    {
        _steps.Add($"deleted after {upstream.Requests.Count} requests");
        return Task.FromResult(found);
    }

    private static string Held(string id, string? identifier = Id) =>
        $$"""[{"_id":"{{id}}","type":"running","created_at":"2026-12-01T08:00:00.000Z"{{(identifier is null ? "" : $",\"identifier\":\"{identifier}\"")}}}]""";

    /// <summary>
    /// An edit is written onto the document upstream holds, which may hold no identifier or another app's. That document
    /// goes when the record was pulled or imported, and stays when an app uploaded it here and there.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "other-app-7")]
    [InlineData(true, null)]
    [InlineData(true, "other-app-7")]
    public async Task The_original_an_edit_was_written_onto_goes_unless_an_app_uploaded_the_record(bool uploaded, string? identifier)
    {
        var upstream = new HeldUpstream { ById = Held(Id, identifier) };

        await Activities(upstream, [new SentDocument(Id, IsNocturnes: uploaded)]).DeletingAsync([Id], () => Delete(upstream), d => d);

        upstream.Writes.Should().Equal(uploaded ? [] : [$"DELETE /api/v1/activity/{Id}"]);
    }

    [Fact]
    public async Task A_caller_that_gives_up_once_the_delete_is_done_does_not_stop_the_rest()
    {
        var upstream = new HeldUpstream { ById = Held(Id) };
        using var caller = new CancellationTokenSource();

        (await Activities(upstream, Id).DeletingAsync([Id], () => { caller.Cancel(); return Delete(upstream); }, d => d, caller.Token)).Should().BeTrue();

        upstream.Writes.Should().Equal($"DELETE /api/v1/activity/{Id}");
    }

    [Fact]
    public async Task What_was_sent_is_asked_once_a_send_under_way_can_find_the_delete_and_every_copy_removed_after_it()
    {
        var upstream = new HeldUpstream { ById = Held(Id), ByIdentifier = Held(OtherId) };

        (await Activities(upstream, Id).DeletingAsync(
            ["row"], () => Delete(upstream), d => d, committed: ids => _steps.Add($"told of {string.Join(',', ids)}"))).Should().BeTrue();

        _steps.Should().Equal("found", "deleted after 0 requests", $"told of row,legacy,{Row}", "asked");
        upstream.Writes.Should().Equal($"DELETE /api/v1/activity/{Id}", $"DELETE /api/v1/activity/{OtherId}");
    }

    [Fact]
    public async Task An_entry_held_under_a_string_id_is_removed_by_a_query()
    {
        var upstream = new HeldUpstream { ByStringId = Held("reading-1", "reading-1") };

        await Entries(upstream, "reading-1").DeletingAsync(["reading-1"], () => Delete(upstream), d => d);

        upstream.Writes.Should().Equal("DELETE /api/v1/entries/?find[_id][$in][0]=reading-1");
    }

    [Fact]
    public async Task An_activity_no_delete_reaches_is_logged_and_left()
    {
        var upstream = new HeldUpstream { ByStringId = Held(Id) };

        await Activities(upstream, Id).DeletingAsync([Id], () => Delete(upstream), d => d);

        upstream.Writes.Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain(Id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Nothing_is_removed_when_nothing_was_sent_or_deleted(bool sent, bool found)
    {
        var upstream = new HeldUpstream { ById = Held(Id) };

        (await Activities(upstream, sent ? [Id] : []).DeletingAsync([Id], () => Delete(upstream, found), d => d)).Should().Be(found);

        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task With_write_back_off_the_delete_runs_alone()
    {
        var upstream = new HeldUpstream { ById = Held(Id), WriteBackEnabled = false };

        (await Activities(upstream, Id).DeletingAsync([Id], () => Delete(upstream), d => d)).Should().BeTrue();

        _steps.Should().Equal("deleted after 0 requests");
        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_a_pull_makes_sends_nothing()
    {
        var upstream = new HeldUpstream { ById = Held(Id) };
        using var pull = NightscoutPull.Begin();

        (await Activities(upstream, Id).DeletingAsync([Id], () => Delete(upstream), d => d)).Should().BeTrue();

        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_upstream_that_fails_leaves_the_delete_done()
    {
        var upstream = new HeldUpstream { Refuses = _ => true };

        (await Activities(upstream, Id).DeletingAsync([Id], () => Delete(upstream), d => d)).Should().BeTrue();

        upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_that_fails_reaches_the_caller_and_removes_nothing()
    {
        var upstream = new HeldUpstream { ById = Held(Id) };

        var act = () => Activities(upstream, Id).DeletingAsync<bool>([Id], () => throw new InvalidOperationException("store"), d => d);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("store");
        upstream.Requests.Should().BeEmpty();
    }
}
