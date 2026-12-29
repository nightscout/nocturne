using Nocturne.Connectors.Dexcom.Services;
using Nocturne.Tests.Shared.Infrastructure;
using System.Reflection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Infrastructure.Data;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// Pins which connectors <c>AddConnectors</c> schedules. A connector installs, appears in the UI and
/// accepts credentials on the strength of its <see cref="ConnectorRegistrationAttribute"/> alone, and
/// nothing ties that to a poll loop — so one that is never scheduled shows as connected and then
/// syncs only when someone presses the button, with no error anywhere.
/// </summary>
public class ConnectorPollingRegistrationTests
{
    private static readonly string[] Polling =
    [
        "CareLink", "Dexcom", "Eversense", "Glooko", "GlookoXt", "Gluroo", "GoogleHealth", "LibreLinkUp",
        "MyFitnessPal", "MyLife", "Nightscout", "NocturneRemote", "Tandem", "Tidepool", "Twiist",
    ];

    /// <summary>
    /// Connectors that never poll: they receive or emit data by another route, so having no
    /// scheduled job is the design, not a gap. HomeAssistant is an outbound notify target the alert
    /// delivery pipeline pushes to. Oura's data arrives as an export archive the user uploads.
    /// </summary>
    private static readonly string[] NonPollingByDesign = ["HomeAssistant", "Oura"];

    public static TheoryData<string> PollingConnectors() => [.. Polling];

    [Theory]
    [MemberData(nameof(PollingConnectors))]
    public void EveryPollingConnector_IsScheduled(string connectorName)
    {
        ScheduledConnectorNames().Should().Contain(connectorName);
    }

    [Fact]
    public void NoConnectorIsScheduledTwiceAndNoneIsMissed()
    {
        // Also guards the theory: an empty registration set would leave every case above vacuous.
        ScheduledConnectorNames().Should().BeEquivalentTo(Polling);
    }

    [Fact]
    public void EveryInstalledConnector_EitherPollsOrIsExemptByDesign()
    {
        InstalledConnectorNames().Should().BeEquivalentTo([.. Polling, .. NonPollingByDesign]);
    }

    /// <summary>
    /// A connector that also runs a real-time listener subclasses the poller. It must be scheduled by
    /// that subclass and by nothing else: a second, generic poller for the same connector would run a
    /// competing sync loop over the same tenants.
    /// </summary>
    [Fact]
    public void ConnectorsWithTheirOwnSubclass_AreScheduledByIt()
    {
        var subclasses = HandWrittenPollers();

        subclasses.Select(t => t.Name).Should().BeEquivalentTo(
            "NightscoutConnectorBackgroundService", "NocturneRemoteConnectorBackgroundService");

        var scheduled = ScheduledPollers();
        foreach (var subclass in subclasses)
        {
            scheduled.Should()
                .ContainSingle(poller => PolledConfigurationOf(poller) == PolledConfigurationOf(subclass))
                .Which.Should().Be(subclass);
        }
    }

    /// <summary>
    /// A connector that declares a sensor cadence is polled just after each reading is due, finding
    /// its newest reading by its data source. One that declared a cadence without a data source would
    /// be left on its interval with nothing to say so.
    /// </summary>
    [Fact]
    public void SensorAlignedConnectors_DeclareTheirCadenceAndADataSource()
    {
        var aligned = ConnectorInstallers.Types()
            .Select(t => t.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false))
            .OfType<ConnectorRegistrationAttribute>()
            .DistinctBy(r => r.ConnectorName)
            .Where(r => r.SensorReadingIntervalSeconds > 0)
            .ToList();

        aligned.Select(r => (r.ConnectorName, r.SensorReadingIntervalSeconds)).Should().BeEquivalentTo(new[]
        {
            ("CareLink", 300),
            ("Dexcom", 300),
            ("Eversense", 300),
            ("LibreLinkUp", 300),
        });
        aligned.Should().OnlyContain(r => !string.IsNullOrEmpty(r.DataSourceId));
    }

    /// <summary>
    /// A configuration write reaches a poller only through the <see cref="ConnectorPollerNudge"/> its
    /// constructor forwards to the base. A hand-written poller that takes the parameter but does not
    /// forward it, or omits it, is scheduled and syncs, but never hears that a tenant saved or enabled
    /// the connector, and never syncs a tenant that had no configuration stored before. Each scheduled
    /// poller is built the way the host builds it and the nudge is asked whether it subscribed.
    /// </summary>
    [Fact]
    public void EveryScheduledPoller_SubscribesToTheNudge()
    {
        var nudge = new ConnectorPollerNudge();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new ConnectorSyncBudget());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IJobLedger>());
        services.AddSingleton(ActiveTenantSnapshotTestDoubles.Unread());
        services.AddSingleton(nudge);
        using var provider = services.BuildServiceProvider();

        foreach (var poller in ScheduledPollers())
        {
            var connectorName = ConnectorRegistrationAttribute.DeclaredOn(PolledConfigurationOf(poller)).ConnectorName;
            ActivatorUtilities.CreateInstance(provider, poller);

            nudge.HasSubscribers(connectorName).Should().BeTrue(
                "{0} must forward ConnectorPollerNudge to the base constructor", poller.Name);
        }
    }

    /// <summary>
    /// The snapshot saves a query and a connection per pass only while every listener poller reads
    /// the one registered instance. Each is built the way the host builds it, over the
    /// snapshot registration the host uses, and asked which snapshot it holds.
    /// </summary>
    [Fact]
    public void EveryListener_ReadsTheOneRegisteredActiveTenantSnapshot()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiCoreServices(new ConfigurationBuilder().Build());
        services.AddSingleton(Mock.Of<IDbContextFactory<NocturneDbContext>>().AsNocturneFactory());
        services.AddTransient<ITenantRepository, TenantRepository>();
        services.AddSingleton(new ConnectorSyncBudget());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IJobLedger>());
        using var provider = services.BuildServiceProvider();
        var registered = provider.GetRequiredService<ActiveTenantSnapshot>();

        var listeners = ScheduledPollers().Where(typeof(IConnectorRealtimeListeners).IsAssignableFrom).ToList();
        listeners.Should().NotBeEmpty();

        foreach (var type in listeners)
        {
            var instance = ActivatorUtilities.CreateInstance(provider, type);
            try
            {
                SnapshotHeldBy(instance).Should().BeSameAs(
                    registered, "{0} must read the registered ActiveTenantSnapshot", type.Name);
            }
            finally
            {
                (instance as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>
    /// A poller asks for the pace on each run, whichever connectors the instance has turned on, and a
    /// configuration save has to reach the same one.
    /// </summary>
    [Fact]
    public void ThePaceOfSharedSources_IsThereWithEveryConnectorTurnedOff_AndHearsOfASave()
    {
        var off = Polling.ToDictionary(name => $"Connectors:{name}:Enabled", string? (_) => "false");
        var services = new ServiceCollection();
        services.AddConnectors(new ConfigurationBuilder().AddInMemoryCollection(off).Build(), typeof(ConnectorBackgroundService<,>));
        using var provider = services.BuildServiceProvider();

        var pace = provider.GetRequiredService<SourcePace>();

        services.Should().NotContain(d => d.ServiceType == typeof(DexcomConnectorService));
        provider.GetServices<IConnectorCacheInvalidator>().Should().Contain(pace);
    }

    /// <summary>
    /// A poller subclassing the abstract base without closing the generic compiles and reads as
    /// registered, but neither the scan nor the executor loop reaches it and its connector is polled
    /// by the generic instead, without the overrides the subclass declares. That is the shape the ten
    /// per-vendor classes had, so it is what rebasing an old branch or copying the old pattern
    /// reintroduces.
    /// </summary>
    [Fact]
    public void APollerThatStopsAtTheAbstractBase_FailsStartup()
    {
        var register = () => new ServiceCollection()
            .AddConnectors(new ConfigurationBuilder().Build(), typeof(FakePoller<,>));

        register.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(OrphanedPoller)}*");
    }

    [Theory]
    [InlineData("Parameters:Connectors:Dexcom:Enabled")]
    [InlineData("Connectors:Dexcom:Enabled")]
    public void DisablingOneConnector_StandsDownOnlyItsPoller(string key)
    {
        var scheduled = ScheduledConnectorNames(Configuration((key, "false")));

        scheduled.Should().NotContain("Dexcom").And.Contain("Glooko");
    }

    [Theory]
    [InlineData("Parameters:Connectors:Settings:Enabled")]
    [InlineData("Connectors:Settings:Enabled")]
    public void DisablingConnectorsGlobally_StandsDownEveryPoller(string key)
    {
        ScheduledConnectorNames(Configuration((key, "false"))).Should().BeEmpty();
    }

    [Theory]
    [InlineData("off")]
    [InlineData("no")]
    [InlineData("0")]
    public void AnEnabledThatIsNoFlag_StandsDownThePollerAsFalseDoes(string text)
    {
        ScheduledConnectorNames(Configuration(("Connectors:Dexcom:Enabled", text)))
            .Should().NotContain("Dexcom").And.Contain("Glooko");
        ScheduledConnectorNames(Configuration(("Connectors:Nightscout:Enabled", text)))
            .Should().NotContain("Nightscout").And.Contain("Glooko");
        ScheduledConnectorNames(Configuration(("Connectors:Settings:Enabled", text))).Should().BeEmpty();
    }

    /// <summary>
    /// The variable the settings schema names turns the poller off with the services it asks for. A poller
    /// scheduled without them fails for every tenant on every pass.
    /// </summary>
    [Theory]
    [MemberData(nameof(PollingConnectors))]
    public void TheEnabledVariable_StandsDownThePollerAndLeavesNoneWithoutItsServices(string connectorName)
    {
        var configuration = Configuration((EnabledVariable(connectorName), "false"));
        var services = new ServiceCollection();
        services.AddConnectors(configuration, typeof(ConnectorBackgroundService<,>));

        ScheduledConnectorNames(configuration).Should().BeEquivalentTo(Polling.Except([connectorName]));
        ScheduledPollers(configuration)
            .Select(poller => typeof(IConnectorConfigurationLoader<>).MakeGenericType(PolledConfigurationOf(poller)))
            .Should().BeSubsetOf(services.Select(d => d.ServiceType));
    }

    [Theory]
    [InlineData("CONNECT_NOCTURNEREMOTE_ENABLED", "NocturneRemote")]
    [InlineData("CONNECT_GOOGLEHEALTH_ENABLED", "GoogleHealth")]
    public void TheEnabledVariableUnderTheConnectorsBareName_StandsDownThePoller(string variable, string connectorName) =>
        ScheduledConnectorNames(Configuration((variable, "false"))).Should().NotContain(connectorName);

    /// <summary>
    /// Installation binds the flag, scheduling and the status read it. Every source and every order of
    /// precedence must give both the same answer.
    /// </summary>
    [Fact]
    public void TheFlagThatIsReadAndTheFlagThatIsBound_AreOneValue()
    {
        string?[] texts = [null, "", "true", "false", "yes"];
        var disagreements =
            from schemaName in texts
            from bareName in texts
            from section in texts
            from shared in texts
            let configuration = Configuration(
                ("CONNECT_NOCTURNE_REMOTE_ENABLED", schemaName),
                ("CONNECT_NOCTURNEREMOTE_ENABLED", bareName),
                ("Connectors:NocturneRemote:Enabled", section),
                ("Connectors:Settings:Enabled", shared))
            let bound = Bound(configuration)
            where bound != (configuration.ConnectorEnabled("NocturneRemote") ?? true)
            select (schemaName, bareName, section, shared, bound);

        disagreements.Should().BeEmpty();

        static bool Bound(IConfiguration configuration)
        {
            var config = new NocturneRemoteConnectorConfiguration();
            configuration.BindConnectorConfiguration(config, "NocturneRemote");
            return config.Enabled;
        }
    }

    [Fact]
    public void AnEnabledVariableThatIsNoFlag_IsReportedUnderTheNameTheSchemaGives() =>
        Configuration(("CONNECT_NOCTURNE_REMOTE_ENABLED", "yes"))
            .BindConnectorConfiguration(new NocturneRemoteConnectorConfiguration(), "NocturneRemote")
            .Should().Equal("CONNECT_NOCTURNE_REMOTE_ENABLED");

    [Fact]
    public void TheEnabledVariable_WinsOverTheSection()
    {
        ScheduledConnectorNames(Configuration(("CONNECT_NIGHTSCOUT_ENABLED", "false"), ("Connectors:Nightscout:Enabled", "true")))
            .Should().NotContain("Nightscout");
        ScheduledConnectorNames(Configuration(("CONNECT_NIGHTSCOUT_ENABLED", "true"), ("Connectors:Nightscout:Enabled", "false")))
            .Should().Contain("Nightscout");
    }

    [Fact]
    public void AnEnabledVariableThatIsNoFlag_LeavesThePollerScheduled() =>
        ScheduledConnectorNames(Configuration(("CONNECT_DEXCOM_ENABLED", "yes"))).Should().Contain("Dexcom");

    /// <summary>
    /// The connector service has to come out of the sync's own scope: the scoped
    /// <c>NocturneDbContext</c> it publishes through is pinned to that scope's tenant, so a service
    /// resolved from the root provider would write one tenant's data under another.
    /// </summary>
    [Fact]
    public async Task ThePoller_SyncsThroughTheConnectorServiceInTheSyncScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<RecordingConnectorService>();
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();

        var config = new PollingTestConfiguration();
        var reporter = Mock.Of<ISyncProgressReporter>();

        var result = await new ExposedPoller()
            .SyncAsync(scope.ServiceProvider, config, CancellationToken.None, reporter);

        result.Success.Should().BeTrue();

        scope.ServiceProvider.GetRequiredService<RecordingConnectorService>().Calls
            .Should().ContainSingle()
            .Which.Should().Be((config, (DateTime?)null, reporter));

        root.GetRequiredService<RecordingConnectorService>().Calls.Should().BeEmpty(
            "resolving from the root provider would escape the sync's tenant scope");
    }

    /// <summary>The name <c>ConnectorConfigurationService</c> gives the flag's variable in the settings schema.</summary>
    private static string EnabledVariable(string connectorName) =>
        $"CONNECT_{ConnectorMetadataService.GetRegistrationByConnectorId(connectorName)!.EnvironmentPrefix}_ENABLED";

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    private static List<string> ScheduledConnectorNames(IConfiguration? configuration = null) =>
        [.. ScheduledPollers(configuration)
            .Select(poller =>
                ConnectorRegistrationAttribute.DeclaredOn(PolledConfigurationOf(poller)).ConnectorName)];

    private static List<Type> ScheduledPollers(IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        services.AddConnectors(
            configuration ?? new ConfigurationBuilder().Build(),
            typeof(ConnectorBackgroundService<,>));

        return [.. services
            .Where(descriptor => descriptor.ServiceType == typeof(IScheduledJob))
            .Select(descriptor => descriptor.ImplementationType!)];
    }

    private static object? SnapshotHeldBy(object instance)
    {
        for (var type = instance.GetType(); type is not null; type = type.BaseType)
        {
            var field = type
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .SingleOrDefault(f => f.FieldType == typeof(ActiveTenantSnapshot));
            if (field is not null)
                return field.GetValue(instance);
        }

        return null;
    }

    private static List<Type> HandWrittenPollers() =>
        [.. typeof(ConnectorBackgroundService<,>).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }
                        && t.BaseType is { IsGenericType: true } baseType
                        && baseType.GetGenericTypeDefinition() == typeof(ConnectorBackgroundService<,>))];

    private static Type PolledConfigurationOf(Type poller)
    {
        for (var current = poller; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType
                && current.GetGenericTypeDefinition() == typeof(ConnectorBackgroundService<,>))
                return current.GetGenericArguments()[1];
        }

        throw new InvalidOperationException($"{poller.Name} is not a connector poller.");
    }

    private static List<string> InstalledConnectorNames() =>
        [.. ConnectorInstallers.Types()
            .Select(t => t.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false)?.ConnectorName)
            .OfType<string>()
            .Distinct()];

    [ConnectorRegistration("PollingTest", "polling-test", "POLLINGTEST", "PollingTest", Manufacturer = null, Relay = false)]
    private sealed class PollingTestConfiguration : BaseConnectorConfiguration;

    private sealed class RecordingConnectorService : IConnectorService<PollingTestConfiguration>
    {
        public List<(PollingTestConfiguration Config, DateTime? Since, ISyncProgressReporter? Reporter)> Calls
        { get; } = [];

        public string ServiceName => nameof(RecordingConnectorService);

        public List<SyncDataType> SupportedDataTypes => [SyncDataType.Glucose];

        public Task<SyncResult> SyncDataAsync(
            SyncRequest request,
            PollingTestConfiguration config,
            CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null) => throw new NotSupportedException();

        public Task<SyncResult> SyncDataAsync(
            PollingTestConfiguration config,
            CancellationToken cancellationToken = default,
            DateTime? since = null,
            ISyncProgressReporter? progressReporter = null)
        {
            Calls.Add((config, since, progressReporter));
            return Task.FromResult(new SyncResult { Success = true });
        }

        public void Dispose() { }
    }

    /// <summary>
    /// The poller pair in miniature. Pointing the scan at this assembly keeps the shape it rejects
    /// out of the API.
    /// </summary>
    private abstract class FakePollerBase<TConfig> : IScheduledJob
        where TConfig : BaseConnectorConfiguration
    {
        public string Name => GetType().Name;

        public JobEnrolment Enrolment => JobEnrolment.PerTenant;

        public Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) => Task.FromResult(JobOutcome.Done);
    }

    private sealed class FakePoller<TService, TConfig> : FakePollerBase<TConfig>
        where TService : class, IConnectorService<TConfig>
        where TConfig : BaseConnectorConfiguration;

    private sealed class OrphanedPoller : FakePollerBase<PollingTestConfiguration>;

    private sealed class ExposedPoller()
        : ConnectorBackgroundService<RecordingConnectorService, PollingTestConfiguration>(
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            NullLogger<ConnectorBackgroundService<RecordingConnectorService, PollingTestConfiguration>>.Instance,
            TimeProvider.System)
    {
        public Task<SyncResult> SyncAsync(
            IServiceProvider scopeProvider,
            PollingTestConfiguration config,
            CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter) =>
            PerformSyncAsync(scopeProvider, config, cancellationToken, progressReporter);
    }
}
