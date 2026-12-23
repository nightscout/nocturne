using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Infrastructure.Outbound.Tests;

public class CachedAddressResolverTests
{
    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private readonly FakeTimeProvider _time = new();
    private readonly Dictionary<string, int> _lookups = new(StringComparer.OrdinalIgnoreCase);

    private OutboundDestination.AddressResolver Counting(
        Func<string, int, IReadOnlyList<IPAddress>>? answer = null) =>
        (host, _) =>
        {
            _lookups[host] = _lookups.GetValueOrDefault(host) + 1;
            return ValueTask.FromResult(answer?.Invoke(host, _lookups[host]) ?? [Public]);
        };

    private OutboundDestination.AddressResolver CachedOver(OutboundDestination.AddressResolver inner) =>
        new CachedAddressResolver(inner, _time).Resolver;

    [Fact]
    public async Task ASecondLookupWithinThirtySeconds_DoesNotAskTheInnerResolver()
    {
        var resolve = CachedOver(Counting());

        var first = await resolve("ns.example", default);
        _time.Advance(TimeSpan.FromSeconds(29.999));
        var second = await resolve("ns.example", default);

        _lookups["ns.example"].Should().Be(1);
        first.Should().Equal(Public);
        second.Should().Equal(Public);
    }

    [Fact]
    public async Task ALookupAtThirtySeconds_AsksTheInnerResolverAgain()
    {
        var resolve = CachedOver(Counting());

        await resolve("ns.example", default);
        _time.Advance(TimeSpan.FromSeconds(30));
        await resolve("ns.example", default);

        _lookups["ns.example"].Should().Be(2);
    }

    [Fact]
    public async Task AnAnswerIsKeptForThirtySecondsFromWhenItArrived_NotFromWhenItWasAsked()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            calls++;
            await release.Task;
            return [Public];
        });

        var pending = resolve("ns.example", default).AsTask();
        _time.Advance(TimeSpan.FromSeconds(20));
        release.SetResult();
        await pending;
        _time.Advance(TimeSpan.FromSeconds(29));
        await resolve("ns.example", default);

        calls.Should().Be(1);
    }

    [Fact]
    public async Task AnEmptyAnswer_IsLookedUpAgainNextTime()
    {
        var resolve = CachedOver(Counting((_, call) => call == 1 ? [] : [Public]));

        var first = await resolve("ns.example", default);
        var second = await resolve("ns.example", default);

        first.Should().BeEmpty();
        second.Should().Equal(Public);
        _lookups["ns.example"].Should().Be(2);
    }

    [Fact]
    public async Task ALookupThatThrows_IsLookedUpAgainNextTime()
    {
        var calls = 0;
        var resolve = CachedOver((_, _) =>
            ++calls == 1 ? throw new InvalidOperationException("boom") : ValueTask.FromResult<IReadOnlyList<IPAddress>>([Public]));

        var act = async () => await resolve("ns.example", default);
        await act.Should().ThrowAsync<InvalidOperationException>();
        var second = await resolve("ns.example", default);

        second.Should().Equal(Public);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task ParallelLookupsOfOneHost_ShareOneLookup()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            return [Public];
        });

        var lookups = Enumerable.Range(0, 20).Select(_ => resolve("ns.example", default).AsTask()).ToArray();
        release.SetResult();
        var answers = await Task.WhenAll(lookups);

        calls.Should().Be(1);
        answers.Should().AllSatisfy(answer => answer.Should().Equal(Public));
    }

    [Fact]
    public async Task ParallelLookupsThatShareAnEmptyAnswer_AreNotKept()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            await release.Task;
            return ++calls == 1 ? [] : [Public];
        });

        var shared = Enumerable.Range(0, 3).Select(_ => resolve("ns.example", default).AsTask()).ToArray();
        release.SetResult();
        var answers = await Task.WhenAll(shared);
        var later = await resolve("ns.example", default);

        answers.Should().AllSatisfy(answer => answer.Should().BeEmpty());
        later.Should().Equal(Public);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task ParallelLookupsThatShareAFailure_AreNotKept()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            await release.Task;
            return ++calls == 1 ? throw new InvalidOperationException("boom") : [Public];
        });

        var shared = Enumerable.Range(0, 3).Select(_ => resolve("ns.example", default).AsTask()).ToArray();
        release.SetResult();
        foreach (var lookup in shared)
            await FluentActions.Awaiting(() => lookup).Should().ThrowAsync<InvalidOperationException>();
        var later = await resolve("ns.example", default);

        later.Should().Equal(Public);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task HostsAreKeyedWithoutRegardToCase()
    {
        var resolve = CachedOver(Counting());

        await resolve("NS.Example", default);
        await resolve("ns.EXAMPLE", default);

        _lookups.Values.Sum().Should().Be(1);
    }

    [Fact]
    public async Task DifferentHosts_AreLookedUpSeparately()
    {
        var resolve = CachedOver(Counting());

        await resolve("a.example", default);
        await resolve("b.example", default);

        _lookups.Should().BeEquivalentTo(new Dictionary<string, int> { ["a.example"] = 1, ["b.example"] = 1 });
    }

    [Fact]
    public async Task ACallerThatCancels_DoesNotCancelTheLookupForOthers()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        CancellationToken seen = default;
        var resolve = CachedOver(async (_, ct) =>
        {
            calls++;
            seen = ct;
            await release.Task;
            return [Public];
        });
        using var cancel = new CancellationTokenSource();

        var cancelled = resolve("ns.example", cancel.Token).AsTask();
        var patient = resolve("ns.example", default).AsTask();
        await cancel.CancelAsync();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        var answer = await patient;

        answer.Should().Equal(Public);
        calls.Should().Be(1);
        seen.CanBeCanceled.Should().BeFalse("the shared lookup answers to no single caller");
    }

    [Fact]
    public async Task ACallerThatCancels_LeavesTheAnswerForTheNextCaller()
    {
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            calls++;
            await release.Task;
            return [Public];
        });
        using var cancel = new CancellationTokenSource();

        var cancelled = resolve("ns.example", cancel.Token).AsTask();
        await cancel.CancelAsync();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        var next = await resolve("ns.example", default);

        next.Should().Equal(Public);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ACallerThatIsAlreadyCancelled_StillLeavesTheAnswerForTheNextCaller()
    {
        // Held, because a lookup that has finished gives its answer to a cancelled caller too.
        var release = new TaskCompletionSource();
        var calls = 0;
        var resolve = CachedOver(async (_, _) =>
        {
            calls++;
            await release.Task;
            return [Public];
        });

        await FluentActions
            .Awaiting(async () => await resolve("ns.example", new CancellationToken(true)))
            .Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        var next = await resolve("ns.example", default);

        next.Should().Equal(Public);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ExpiredHosts_AreDroppedWhenANewHostIsLookedUp()
    {
        var cache = new CachedAddressResolver(Counting(), _time);
        for (var i = 0; i < 50; i++)
            await cache.Resolver($"host{i}.example", default);
        cache.Count.Should().Be(50);

        _time.Advance(Lifetime);
        await cache.Resolver("fresh.example", default);

        cache.Count.Should().Be(1);
    }

    private static TimeSpan Lifetime => CachedAddressResolver.Lifetime;
}
