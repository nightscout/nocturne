using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.WriteBack;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.WriteBack;

/// <summary>A delete waits five seconds at most for the upstream, which goes on removing what it was told to.</summary>
[Trait("Category", "Unit")]
public class DetachedUpstreamRemovalTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly Mock<IUpstreamDeletion<Profile>> _upstream = new();

    private DetachedUpstreamRemoval Removal(bool installed = true)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Mock.Of<ITenantAccessor>());
        services.AddScoped(_ => Mock.Of<ICategoryReadContext>());
        if (installed)
            services.AddScoped(_ => _upstream.Object);
        return new DetachedUpstreamRemoval(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), _time,
            NullLogger<DetachedUpstreamRemoval>.Instance);
    }

    [Fact]
    public async Task ASlowUpstream_HoldsTheAnswerForFiveSeconds_AndIsNotCancelled()
    {
        var done = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        CancellationToken passed = default;
        _upstream.Setup(u => u.RemoveAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<string> _, CancellationToken ct) =>
            {
                passed = ct;
                started.SetResult();
                return done.Task;
            });

        var answer = Removal().RemoveAsync<Profile>(["a"]);
        await started.Task;
        _time.Advance(TimeSpan.FromSeconds(4.9));
        answer.IsCompleted.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(0.1));

        await answer.WaitAsync(TimeSpan.FromSeconds(30));
        passed.CanBeCanceled.Should().BeFalse();
        done.SetResult();
    }

    [Fact]
    public async Task AFailure_NeverReachesTheCaller()
    {
        _upstream.Setup(u => u.RemoveAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("gone"));

        await Removal().RemoveAsync<Profile>(["a"]);

        _upstream.Verify(u => u.RemoveAsync(new[] { "a" }, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NothingSent_OrNoConnector_AsksNoUpstream()
    {
        await Removal().RemoveAsync<Profile>([]);
        await Removal(installed: false).RemoveAsync<Profile>(["a"]);

        _upstream.VerifyNoOtherCalls();
    }
}
