using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.Health;
using Nocturne.Infrastructure.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Tests.Migration;

/// <summary>A logger that keeps the message of every exception it is given.</summary>
internal sealed class ExceptionLog : ILogger
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (exception is not null)
            Messages.Add(exception.Message);
    }
}

/// <summary>
/// Runs a real <see cref="MigrationJob"/> in API mode against a stubbed Nightscout, with the entry
/// import and every decomposer mocked out — what the source answers is the input under test, not
/// what the writers do with it.
/// </summary>
internal static class MigrationJobHarness
{
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Answers each request from <paramref name="respond"/>, keyed on the path alone.</summary>
    internal sealed class RoutedNightscout(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.AbsolutePath));
    }

    /// <summary>Answers each request from <paramref name="respond"/>, given the whole URI with its query.</summary>
    internal sealed class RoutedNightscoutWithQuery(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    internal static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body = "[]") =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    /// <summary>A Nightscout that answers each path in <paramref name="bodies"/> with its body and every other path with a 404.</summary>
    public static HttpMessageHandler Serving(IReadOnlyDictionary<string, string> bodies) => new RoutedNightscout(path =>
        bodies.TryGetValue(path, out var body) ? Json(System.Net.HttpStatusCode.OK, body) : Json(System.Net.HttpStatusCode.NotFound));

    public static HttpMessageHandler Serving(string path, string body) =>
        Serving(new Dictionary<string, string> { [path] = body });

    /// <summary>
    /// The service over <paramref name="provider"/>. A provider with no data services gets a factory
    /// that opens nothing, for the tests that never reach the database.
    /// </summary>
    public static MigrationJobService CreateService(
        IServiceProvider provider, IConfiguration? configuration = null, TimeProvider? time = null,
        ILogger<MigrationJobService>? logger = null) => new(
        logger ?? NullLogger<MigrationJobService>.Instance,
        provider,
        configuration ?? new ConfigurationBuilder().Build(),
        provider.GetService<INocturneDbContextFactory>() ?? Mock.Of<INocturneDbContextFactory>(),
        new MarkingSecrets(),
        time ?? TimeProvider.System);

    /// <summary>Runs the tenant's live job slice by slice until it ends.</summary>
    public static async Task RunToEndAsync(MigrationJobService service, TenantContext tenant)
    {
        using var timeout = new CancellationTokenSource(Eventually.DefaultPatience);
        while (await service.RunSliceAsync(tenant, timeout.Token))
        {
        }
    }

    /// <param name="entryOutcome">What the entry import reports for each page; empty when omitted.</param>
    /// <param name="treatmentOutcome">What the treatment import reports for each page; empty when omitted.</param>
    /// <param name="profileOutcome">What the profile decomposer reports for each profile; empty when omitted.</param>
    /// <param name="deviceStatusOutcome">What the device status import reports for each page; empty when omitted.</param>
    /// <param name="interceptor">Attached to every <see cref="NocturneDbContext"/> the provider creates.</param>
    /// <param name="database">Configures the store every context opens; a fresh in-memory one when omitted.</param>
    /// <param name="deviceStatusSources">Receives the data source each device status import page was given.</param>
    /// <param name="activityPages">Receives every activity the import hands the decomposer.</param>
    /// <param name="processing">The purifier the import writes through; a mock that changes nothing when omitted.</param>
    /// <param name="activityOutcome">What the activity decomposer reports for each page; empty when omitted.</param>
    public static ServiceProvider BuildProvider(
        HttpMessageHandler handler,
        Func<IReadOnlyList<Entry>, DecompositionResult>? entryOutcome = null,
        Func<IReadOnlyList<Treatment>, DecompositionResult>? treatmentOutcome = null,
        Func<Profile, InvalidatingDecomposition<Profile>>? profileOutcome = null,
        IInterceptor? interceptor = null,
        Func<IReadOnlyList<DeviceStatus>, DecompositionResult>? deviceStatusOutcome = null,
        Action<DbContextOptionsBuilder>? database = null,
        List<string?>? deviceStatusSources = null,
        List<Activity>? activityPages = null,
        IDocumentProcessingService? processing = null,
        Func<IReadOnlyList<Activity>, ActivityDecomposition>? activityOutcome = null)
    {
        var inMemory = $"migration-{Guid.NewGuid():N}";
        database ??= o => o.UseInMemoryDatabase(inMemory);

        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.ImportEntriesAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Entry> page, CancellationToken _) =>
                entryOutcome?.Invoke(page) ?? new DecompositionResult());

        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(s => s.ImportTreatmentsAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Treatment> page, CancellationToken _) =>
                treatmentOutcome?.Invoke(page) ?? new DecompositionResult());

        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses
            .Setup(s => s.ImportDeviceStatusesAsync(It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> page, string? source, CancellationToken _) =>
            {
                deviceStatusSources?.Add(source);
                return deviceStatusOutcome?.Invoke(page) ?? new DecompositionResult();
            });

        var profiles = new Mock<IProfileDecomposer>();
        profiles
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Profile> batch, WriteOrigin _, CancellationToken _) =>
                profileOutcome?.Invoke(batch.Single()) ?? new InvalidatingDecomposition<Profile>());

        var activities = new Mock<IActivityDecomposer>().OutsideAPull();
        activities
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> page, WriteOrigin _, CancellationToken _) =>
            {
                activityPages?.AddRange(page);
                return activityOutcome?.Invoke(page) ?? new ActivityDecomposition();
            });

        return new ServiceCollection()
            .AddDbContextFactory<NocturneDbContext>(o =>
            {
                database(o);
                if (interceptor is not null)
                    o.AddInterceptors(interceptor);
            })
            .AddDataServices()
            .AddSingleton(AccountLinkRoutes.Off)
            .AddScoped<ITenantAccessor, SettableTenantAccessor>()
            .AddScoped<IAuditContext, AuditContext>()
            .AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [Nocturne.Core.Constants.ServiceNames.ConfigKeys.InstanceKey] = "test-instance-key",
                })
                .Build())
            .AddSingleton(entries.Object)
            .AddSingleton(Mock.Of<IRejectedUploadRecorder>())
            .AddSingleton(treatments.Object)
            .AddSingleton(deviceStatuses.Object)
            .AddSingleton(profiles.Object)
            .AddSingleton(activities.Object)
            .AddFoodServices()
            .AddSingleton(processing ?? Mock.Of<IDocumentProcessingService>())
            .AddLogging()
            .AddSingleton<IPrivateAddressRule, EveryPrivateAddress>()
            .BuildServiceProvider();
    }

    public static Task<MigrationJobStatus> RunAsync(
        IServiceProvider provider, params string[] collections) =>
        RunAsync(provider, onCreated: null, collections);

    /// <summary>A tenant to run several jobs under, so their runs share one migration source row.</summary>
    public static TenantContext NewTenant(Guid? tenantId = null) => new(
        tenantId ?? Guid.CreateVersion7(), "migrated", "Migrated Tenant", true, IsDemo: false);

    /// <summary>
    /// <paramref name="onCreated"/> receives the job before it starts, so a test's stub source can
    /// cancel it mid-fetch the way the user's Cancel button does. The range is read as one part
    /// unless <paramref name="readFirst"/> is given: most stub sources here ignore the date filter,
    /// and what they test is how one part is paged.
    /// </summary>
    public static async Task<MigrationJobStatus> RunAsync(
        IServiceProvider provider,
        Action<MigrationJob>? onCreated,
        string[] collections,
        ILogger? logger = null,
        string nightscoutUrl = "https://example-nightscout.invalid",
        TenantContext? owner = null,
        Guid? tenantId = null,
        TimeProvider? time = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        TimeSpan? readFirst = null,
        string? apiSecret = null)
    {
        var tenant = owner ?? NewTenant(tenantId);

        var job = new MigrationJob(
            Guid.CreateVersion7(),
            tenant.TenantId,
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = nightscoutUrl,
                NightscoutApiSecret = apiSecret,
                Collections = [.. collections],
                StartDate = startDate,
                EndDate = endDate,
            },
            new MigrationJobInfo
            {
                Id = Guid.CreateVersion7(),
                Mode = MigrationMode.Api,
                CreatedAt = DateTime.UtcNow,
            },
            tenant,
            logger ?? NullLogger.Instance,
            provider,
            time ?? TimeProvider.System)
        {
            ReadFirst = readFirst,
        };

        onCreated?.Invoke(job);

        await job.ExecuteAsync(TimeSpan.MaxValue, CancellationToken.None);

        return job.GetStatus();
    }
}
