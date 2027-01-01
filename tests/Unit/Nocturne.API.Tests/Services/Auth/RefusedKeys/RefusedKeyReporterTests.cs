using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth.RefusedKeys;

/// <summary>
/// What the reporter does around a request: it never touches the answer, it survives a store that
/// fails, and it tells the owners at most once a minute. Which requests count is pinned over HTTP in
/// <c>RefusedKeyIntegrationTests</c>.
/// </summary>
public class RefusedKeyReporterTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "default", "Default", true, false);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 8, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly Mock<IOAuthGrantRepository> _grants = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly RefusedKeyLog _log;

    public RefusedKeyReporterTests() => _log = new RefusedKeyLog(_clock);

    private sealed class RecordingNotifier() : RefusedKeyNotifier(
        Mock.Of<ITenantOwnerResolver>(), Mock.Of<IInAppNotificationService>(), Mock.Of<IInAppNotificationRepository>(),
        NullLogger<RefusedKeyNotifier>.Instance)
    {
        private readonly List<int> _counts = [];

        internal int[] Counts
        {
            get
            {
                lock (_counts)
                    return [.. _counts];
            }
        }

        internal bool Fails { get; set; }

        public override Task<bool> NotifyAsync(Guid tenantId, RefusedKeyNotice notice, CancellationToken ct)
        {
            lock (_counts)
                _counts.Add(notice.Count);
            return Task.FromResult(!Fails);
        }
    }

    private RefusedKeyReporter Reporter(IServiceScopeFactory? scopes = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.AddScoped(_ => Mock.Of<ICategoryReadContext>());
        services.AddScoped(_ => _grants.Object);
        services.AddScoped(_ => Mock.Of<ITenantMembershipRepository>());
        services.AddScoped<RefusedKeyNotifier>(_ => _notifier);
        var lifetime = new Mock<IHostApplicationLifetime>();
        return new RefusedKeyReporter(
            scopes ?? services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            _log, _clock, lifetime.Object, NullLogger<RefusedKeyReporter>.Instance);
    }

    private static DefaultHttpContext Request(PresentedKey? key = null)
    {
        var context = new DefaultHttpContext();
        context.SetTenantContext(Tenant);
        context.SetAuthContext(AuthContext.Unauthenticated());
        context.PresentKey(key ?? PresentedKey.Unmatched(DirectGrantLookups.OfToken("noc_wrong")));
        return context;
    }

    private static async Task Eventually(Func<bool> holds, string because)
    {
        for (var i = 0; i < 500 && !holds(); i++)
            await Task.Delay(10);
        holds().Should().BeTrue(because);
    }

    [Fact]
    public async Task A_refused_answer_is_the_same_when_recording_fails()
    {
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(s => s.CreateScope()).Throws(new InvalidOperationException("no scope"));
        var context = Request();
        var middleware = new RefusedKeyMiddleware(
            c =>
            {
                c.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            },
            Reporter(scopes.Object));

        for (var i = 0; i < 3; i++)
            await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        await Eventually(() => _log.GetOpen(Tenant.TenantId) is { Count: 3, Lines.Count: 0 }, "a key that cannot be named still counts");
    }

    [Fact]
    public void Observing_never_throws()
    {
        var context = Request();
        var broken = new Mock<IServiceProvider>();
        broken.Setup(s => s.GetService(It.IsAny<Type>())).Throws(new InvalidOperationException("resolver"));
        context.RequestServices = broken.Object;

        var observe = () => Reporter().Observe(context);

        observe.Should().NotThrow();
    }

    [Fact]
    public async Task The_answer_does_not_wait_for_the_key_to_be_named()
    {
        var naming = new TaskCompletionSource<OAuthGrantRecord?>();
        _grants.Setup(g => g.FindNewestDirectGrantAsync(It.IsAny<DirectGrantLookup>(), It.IsAny<CancellationToken>()))
            .Returns(naming.Task);
        var reporter = Reporter();

        for (var i = 0; i < 3; i++)
            reporter.Observe(Request());

        _log.GetOpen(Tenant.TenantId).Should().BeNull();
        naming.SetResult(null);
        await Eventually(() => _log.GetOpen(Tenant.TenantId)?.Count == 3, "each refusal is counted once named");
    }

    [Fact]
    public async Task A_flood_is_counted_whole_and_named_only_in_part()
    {
        var naming = new TaskCompletionSource<OAuthGrantRecord?>();
        _grants.Setup(g => g.FindNewestDirectGrantAsync(It.IsAny<DirectGrantLookup>(), It.IsAny<CancellationToken>()))
            .Returns(naming.Task);
        var reporter = Reporter();
        const int flood = 500;

        for (var i = 0; i < flood; i++)
            reporter.Observe(Request());
        naming.SetResult(null);

        await Eventually(() => _log.GetOpen(Tenant.TenantId)?.Count == flood, "every refusal counts");
        _log.GetOpen(Tenant.TenantId)!.Lines.Sum(l => l.Count).Should().BeInRange(
            RefusedKeyReporter.MaxQueued, RefusedKeyReporter.MaxQueued + 1);
    }

    [Fact]
    public async Task Owners_are_told_at_once_and_then_once_a_minute_with_the_last_refusal_included()
    {
        var reporter = Reporter();
        for (var i = 0; i < 3; i++)
            reporter.Observe(Request());
        await Eventually(() => _notifier.Counts.Length == 1, "an opening notice is sent at once");
        var first = _notifier.Counts[0];

        for (var i = 0; i < 5; i++)
            reporter.Observe(Request());
        await Eventually(() => _log.GetOpen(Tenant.TenantId)?.Count == 8, "each refusal counts at once");
        await Task.Delay(100);
        _notifier.Counts.Should().Equal(first);

        _clock.Advance(TimeSpan.FromMinutes(1));

        await Eventually(() => _notifier.Counts.Length == 2, "the update follows after a minute");
        _notifier.Counts[1].Should().Be(8);
    }

    [Fact]
    public async Task A_notice_that_could_not_be_stored_is_sent_again_without_another_refusal()
    {
        _notifier.Fails = true;
        var reporter = Reporter();
        for (var i = 0; i < 3; i++)
            reporter.Observe(Request());
        await Eventually(() => _notifier.Counts.Length == 1, "the notice is tried at once");
        await Task.Delay(50);
        _notifier.Fails = false;

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Eventually(() => _notifier.Counts.Length == 2, "it is tried again after a minute");

        await Task.Delay(50);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(100);
        _notifier.Counts.Should().HaveCount(2, "one that was stored is not sent again");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_that_ran_out_never_counts_unnamed(bool storeFails)
    {
        var naming = new TaskCompletionSource<OAuthGrantRecord?>();
        _grants.Setup(g => g.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).Returns(naming.Task);
        var reporter = Reporter();
        for (var i = 0; i < RefusedKeyReporter.MaxQueued + 10; i++)
            reporter.Observe(Request(PresentedKey.OfExpiredToken(Guid.CreateVersion7())));
        if (storeFails)
            naming.SetException(new IOException("the database is away"));
        else
            naming.SetResult(null);

        await Eventually(
            () => _grants.Invocations.Count >= RefusedKeyReporter.MaxQueued, "every queued refusal is looked at");
        await Task.Delay(50);
        for (var i = 0; i < 3; i++)
            reporter.Observe(Request());

        await Eventually(() => _log.GetOpen(Tenant.TenantId) is not null, "a wrong key counts");
        _log.GetOpen(Tenant.TenantId)!.Count.Should().Be(3);
    }

    [Fact]
    public async Task A_request_that_throws_reports_nothing()
    {
        var middleware = new RefusedKeyMiddleware(_ => throw new IOException("the database is away"), Reporter());

        for (var i = 0; i < 3; i++)
            await middleware.Invoking(m => m.InvokeAsync(Request())).Should().ThrowAsync<IOException>();

        await Task.Delay(100);
        _log.GetOpen(Tenant.TenantId).Should().BeNull();
    }
}
