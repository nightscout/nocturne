using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.AppPush;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.AppPush;

/// <summary>What a committed write asks of the widget pushes, and that nothing behind it reaches the upload.</summary>
public sealed class AppPushSubscriberTests : IAsyncDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly Mock<IJobLedger> _ledger = new();
    private readonly Mock<IAppPushSender> _sender = new();
    private readonly TenantContext _site = new(Guid.CreateVersion7(), "site", "Site", IsActive: true, IsDemo: false);
    private readonly System.Threading.Channels.Channel<Guid> _requested = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    private readonly ListLogger<AppPushSubscriber> _log = new();
    private readonly AppPushRequests _requests;

    public AppPushSubscriberTests()
    {
        _sender.Setup(s => s.CanSend).Returns(true);
        OnRequest(_ => Task.CompletedTask);
        _requests = new AppPushRequests(_ledger.Object, _clock, NullLogger<AppPushRequests>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _requests.StopAsync(default);
        _requests.Dispose();
    }

    public static TheoryData<string, bool> Writes => new()
    {
        { "live", true },
        { "live beside older ones", true },
        { "backfill", false },
        { "old reading", false },
        { "correction", false },
        { "deletion", false },
        { "restored", false },
        { "other type", false },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Only_a_live_write_that_adds_a_current_reading_asks_for_a_run(string write, bool asks)
    {
        await _requests.StartAsync(default);
        await AnnounceAsync(Write(write));

        // A site of its own marks the end of what the write asked for.
        var end = Guid.CreateVersion7();
        _requests.Ask(end);
        List<Guid> requested = [await NextAsync()];
        if (requested[0] != end)
            requested.Add(await NextAsync());

        requested.Should().Equal(asks ? [_site.TenantId, end] : [end]);
    }

    private RecordsChanged Write(string kind)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        SensorGlucose current = new() { Id = Guid.CreateVersion7(), Timestamp = now, Mgdl = 110 };
        SensorGlucose old = new() { Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-3), Mgdl = 110 };
        return kind switch
        {
            "live" => RecordsChanged.Of(WriteOrigin.Live, created: [current]),
            "live beside older ones" => RecordsChanged.Of(WriteOrigin.Live, created: [old, current]),
            "backfill" => RecordsChanged.Of(WriteOrigin.Backfill, created: [current]),
            "old reading" => RecordsChanged.Of(WriteOrigin.Live, created: [old]),
            "correction" => RecordsChanged.Of(WriteOrigin.Live, updated: [current]),
            "deletion" => RecordsChanged.Of(WriteOrigin.Live, deleted: [current]),
            "restored" => new([RecordsChanged.Of(WriteOrigin.Live, created: [current]).Changes[0] with { Reannounced = true }]),
            "other type" => RecordsChanged.Of(WriteOrigin.Live, created: [new Bolus { Id = Guid.CreateVersion7(), Timestamp = now }]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    [Fact]
    public async Task With_no_sender_a_write_is_not_even_looked_at()
    {
        _sender.Setup(s => s.CanSend).Returns(false);

        // Reading any change of this batch throws.
        await Subscriber().OnChangedAsync(new RecordsChanged(null!), default);

        _log.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task A_ledger_that_hangs_or_throws_neither_fails_nor_holds_an_upload_and_the_next_reading_asks_again()
    {
        var hangs = new TaskCompletionSource();
        var calls = 0;
        OnRequest(_ => Interlocked.Increment(ref calls) switch
        {
            1 => hangs.Task, // It ignores its token, as a driver that is stuck does.
            2 => throw new InvalidOperationException("the database is down"),
            _ => Task.CompletedTask,
        });
        await _requests.StartAsync(default);

        Announced().IsCompletedSuccessfully.Should().BeTrue();
        await NextAsync();
        Announced().IsCompletedSuccessfully.Should().BeTrue();
        _requested.Reader.TryRead(out _).Should().BeFalse("the first request still hangs");

        _clock.Advance(AppPushRequests.RequestTimeout);
        await NextAsync();
        Announced().IsCompletedSuccessfully.Should().BeTrue();
        (await NextAsync()).Should().Be(_site.TenantId);
    }

    [Fact]
    public async Task A_fault_of_the_subscriber_is_logged_and_does_not_reach_the_upload()
    {
        _sender.Setup(s => s.CanSend).Throws(new InvalidOperationException("broken"));

        await Subscriber().OnChangedAsync(Write("live"), default);

        _log.Messages.Should().ContainSingle();
    }

    [Fact]
    public async Task A_reading_asks_for_the_runs_of_both_jobs()
    {
        await _requests.StartAsync(default);

        await Announced();
        await NextAsync();

        foreach (var job in new[] { WidgetPushJob.JobName, LiveActivityPushJob.JobName })
            _ledger.Verify(l => l.RequestAsync(job, _site.TenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_burst_that_waits_is_one_request()
    {
        for (var i = 0; i < 100; i++)
            await AnnounceAsync(Write("live"));
        await _requests.StartAsync(default);
        await NextAsync();

        var end = Guid.CreateVersion7();
        _requests.Ask(end);
        (await NextAsync()).Should().Be(end);
    }

    private Task Announced() => AnnounceAsync(Write("live"));

    private Task AnnounceAsync(RecordsChanged batch) => Subscriber().OnChangedAsync(batch, default);

    private AppPushSubscriber Subscriber()
    {
        var tenant = new HttpContextTenantAccessor();
        tenant.SetTenant(_site);
        return new AppPushSubscriber(tenant, _sender.Object, _requests, _clock, _log);
    }

    private void OnRequest(Func<Guid, Task> respond) =>
        _ledger.Setup(l => l.RequestAsync(WidgetPushJob.JobName, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid? site, CancellationToken _) =>
            {
                _requested.Writer.TryWrite(site!.Value);
                return respond(site.Value);
            });

    private Task<Guid> NextAsync() => _requested.Reader.ReadAsync().AsTask().WaitAsync(Eventually.DefaultPatience);
}
