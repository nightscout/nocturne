using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Push = Nocturne.API.Services.AppPush.AppPush;

namespace Nocturne.API.Tests.Services.AppPush;

/// <summary>
/// One server of the push jobs, from the announced write through the job ledger to the sender. It runs the job
/// that it is given alone, over the database that the test gives it.
/// </summary>
internal sealed class AppPushServer : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly TimeProvider _clock;
    private readonly string _job;
    private readonly AppPushRequests _requests;
    private readonly IAppPushSender _sender;

    public AppPushServer(
        string connectionString, TimeProvider clock, TimeSpan gap, bool canSend, IAppPushSender? sender, string appId,
        string job = WidgetPushJob.JobName, Action<IServiceCollection>? add = null)
    {
        (_clock, _job) = (clock, job);
        Sender = new RecordingSender { CanSend = canSend };
        _sender = sender ?? Sender;
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        services.AddDbContextFactory<NocturneDbContext>(o => o.UseTenantInterceptor(connectionString));
        services.AddScoped<IAuditContext, AuditContext>();
        services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
        services.AddDataServices();
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton(clock);
        services.AddTransient<IJobLedger, JobLedgerRepository>();
        services.AddSingleton(Mock.Of<IOAuthTokenRevocationCache>());
        services.AddScoped<ISensorGlucoseRepository, SensorGlucoseRepository>();
        services.AddSingleton(Mock.Of<IDemoModeService>());
        services.AddScoped<DemoReadScope>();
        services.AddSingleton(Mock.Of<IPrimaryCgm>());
        services.AddScoped<ICanonicalGlucoseService, CanonicalGlucoseService>();
        services.AddScoped<GrantAccess>();
        services.AddScoped<AppPushTokens>();
        services.AddSingleton(_sender);
        services.Configure<AppPushOptions>(options =>
        {
            options.AllowedAppIds = [appId];
            options.MinimumGap = gap;
        });
        services.AddSingleton<IScheduledJob, WidgetPushJob>();
        services.AddSingleton<IScheduledJob, LiveActivityPushJob>();
        add?.Invoke(services);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var ledger = _provider.GetRequiredService<IJobLedger>();
        Scheduler = new JobScheduler(
            _provider.GetServices<IScheduledJob>().Where(known => known.Name == job), ledger, _provider, clock,
            new JobMetrics(_provider.GetRequiredService<IMeterFactory>()),
            Options.Create(new JobSchedulerOptions()), _provider.GetRequiredService<ILogger<JobScheduler>>());

        var asking = new Mock<IJobLedger>();
        asking.Setup(l => l.RequestAsync(job, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, Guid? site, CancellationToken ct) =>
            {
                await ledger.RequestAsync(name, site, ct);
                Asked.Enqueue(site!.Value);
            });
        _requests = new AppPushRequests(asking.Object, clock, NullLogger<AppPushRequests>.Instance);
        _requests.StartAsync(default).GetAwaiter().GetResult();
    }

    public RecordingSender Sender { get; }

    public JobScheduler Scheduler { get; }

    public ListLoggerProvider Logs { get; } = new();

    public ConcurrentQueue<Guid> Asked { get; } = new();

    private int _announced;

    public async Task AnnounceAsync(Guid site, SensorGlucose reading)
    {
        var tenant = new HttpContextTenantAccessor();
        tenant.SetTenant(Site(site));
        _announced = Asked.Count;
        await new AppPushSubscriber(tenant, _sender, _requests, _clock, NullLogger<AppPushSubscriber>.Instance)
            .OnChangedAsync(RecordsChanged.Of(WriteOrigin.Live, created: [reading]), default);
    }

    /// <summary>Waits until the last <see cref="AnnounceAsync"/> is in the ledger.</summary>
    public Task AskedAsync(Guid site) =>
        Eventually.UntilAsync($"the run of site {site} to be requested", () => Asked.Count > _announced);

    public Task AskAsync(Guid site) =>
        _provider.GetRequiredService<IJobLedger>().RequestAsync(_job, site, default);

    /// <summary>The number of runs that were due and ran.</summary>
    public async Task<int> RunAsync()
    {
        var started = await Scheduler.PollAsync(default);
        await Scheduler.DrainAsync();
        // A run that fails sends nothing too.
        Logs.Logger.Described.Where(line => line.Contains("Scheduled job")).Should().BeEmpty();
        return started;
    }

    public async Task<T> InSiteAsync<T>(Guid site, Func<IServiceProvider, Task<T>> read)
    {
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(Site(site));
        return await read(scope.ServiceProvider);
    }

    private static TenantContext Site(Guid id) => new(id, $"tenant-{id:N}", "Test", IsActive: true, IsDemo: false);

    public async ValueTask DisposeAsync()
    {
        await _requests.StopAsync(default);
        _requests.Dispose();
        await _provider.DisposeAsync();
    }
}

/// <summary>A sender that keeps what it gets.</summary>
internal sealed class RecordingSender : IAppPushSender
{
    private readonly ConcurrentQueue<Push> _sent = new();

    public bool CanSend { get; init; }

    /// <summary>For the environment of each token that a test seeds, unless it is in <see cref="HeldIn"/>.</summary>
    public DateTimeOffset? Held { get; set; }

    public Dictionary<string, DateTimeOffset> HeldIn { get; } = [];

    public DateTimeOffset? HeldUntil(string environment) =>
        HeldIn.TryGetValue(environment, out var until) ? until : Held;

    public Func<Push, CancellationToken, Task>? OnSend { get; set; }

    /// <summary>What <see cref="SendAsync"/> says after <see cref="OnSend"/>.</summary>
    public AppPushResult Answer { get; set; } = new(AppPushOutcome.Sent);

    public IReadOnlyCollection<Push> Sent => _sent;

    public async Task<AppPushResult> SendAsync(Push push, CancellationToken ct)
    {
        _sent.Enqueue(push);
        await (OnSend?.Invoke(push, ct) ?? Task.CompletedTask);
        return Answer;
    }
}
