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
    private readonly List<string> _steps = [];

    private NightscoutActivityWriteBackSink Activities(HeldUpstream upstream, params string[] sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Keys<IDecomposedActivityKeys>(upstream, sent), _logger);

    private NightscoutEntryWriteBackSink Entries(HeldUpstream upstream, params string[] sent) => new(
        upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Keys<IDecomposedEntryKeys>(upstream, sent),
        NullLogger<NightscoutEntryWriteBackSink>.Instance);

    private T Keys<T>(HeldUpstream upstream, string[] sent) where T : class, IWriteBackSentKeys =>
        upstream.Record<T>(keys => keys
            .Setup(k => k.GetSentKeysAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _steps.Add("asked"))
            .ReturnsAsync(sent.ToHashSet()));

    private Task<bool> Delete(HeldUpstream upstream, bool found = true)
    {
        _steps.Add($"deleted after {upstream.Requests.Count} requests");
        return Task.FromResult(found);
    }

    private static string Held(string id, string? identifier = Id) =>
        $$"""[{"_id":"{{id}}","type":"running","created_at":"2026-12-01T08:00:00.000Z"{{(identifier is null ? "" : $",\"identifier\":\"{identifier}\"")}}}]""";

    /// <summary>An edit of an imported record is written onto the document the import read, which holds no identifier.</summary>
    [Fact]
    public async Task The_original_of_an_imported_record_stays()
    {
        var upstream = new HeldUpstream { ById = Held(Id, identifier: null) };

        await Activities(upstream, Id).DeletingAsync([Id], () => Delete(upstream), d => d);

        upstream.Writes.Should().BeEmpty();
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
    public async Task What_was_sent_is_asked_before_the_delete_and_every_copy_removed_after_it()
    {
        var upstream = new HeldUpstream { ById = Held(Id), ByIdentifier = Held(OtherId) };

        (await Activities(upstream, Id).DeletingAsync(["row"], () => Delete(upstream), d => d)).Should().BeTrue();

        _steps.Should().Equal("asked", "deleted after 0 requests");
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
