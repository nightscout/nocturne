using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Options for configuring a connector via AddConnector
/// </summary>
public sealed class ConnectorOptions
{
    /// <summary>
    ///     Server mapping for region-based server resolution.
    ///     Key: region code (e.g., "US", "EU"), Value: server URL
    /// </summary>
    public Dictionary<string, string>? ServerMapping { get; init; }

    /// <summary>
    ///     Default server URL if no region mapping matches
    /// </summary>
    public string? DefaultServer { get; init; }

    /// <summary>
    ///     Function to extract the server/region from the configuration
    /// </summary>
    public Func<BaseConnectorConfiguration, string>? GetServerRegion { get; init; }

    /// <summary>
    ///     Additional headers to include in HTTP requests
    /// </summary>
    public Dictionary<string, string>? AdditionalHeaders { get; init; }

    /// <summary>
    ///     Custom User-Agent string
    /// </summary>
    public string? UserAgent { get; init; }

    /// <summary>
    ///     Request timeout
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    ///     Connection timeout
    /// </summary>
    public TimeSpan? ConnectTimeout { get; init; }

    /// <summary>
    ///     Whether to add resilience policies (retry, circuit breaker)
    /// </summary>
    public bool AddResilience { get; init; }
}

public static class ConnectorServiceCollectionExtensions
{
    /// <param name="services">Service collection</param>
    extension(IServiceCollection services)
    {
        public IServiceCollection AddBaseConnectorServices()
        {
            services.TryAddSingleton<IRetryDelayStrategy, ProductionRetryDelayStrategy>();

            return services;
        }

        /// <summary>
        ///     Adds the registered <typeparamref name="TInvalidator"/> singleton to the
        ///     <see cref="IConnectorCacheInvalidator"/>s a configuration save runs, once however many
        ///     installers add it. The save runs every one registered, so this neither suppresses nor
        ///     is suppressed by another cache's invalidator, whichever registers first.
        /// </summary>
        public IServiceCollection AddConnectorCacheInvalidator<TInvalidator>()
            where TInvalidator : class, IConnectorCacheInvalidator
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectorCacheInvalidator, TInvalidator>(
                provider => provider.GetRequiredService<TInvalidator>()));

            return services;
        }

        /// <summary>Has the host warn, when it starts, of each setting that could not be read.</summary>
        /// <param name="keys">The settings' configuration keys, never their values.</param>
        public IServiceCollection AddRefusedConnectorSettings(IReadOnlyCollection<string> keys)
        {
            if (keys.Count > 0)
            {
                services.AddSingleton(new RefusedConnectorSettings(keys));
                services.AddHostedService<RefusedConnectorSettingsWarning>();
            }

            return services;
        }

        /// <summary>
        ///     Binds the connector's startup configuration under the name its
        ///     <see cref="ConnectorRegistrationAttribute"/> declares, and registers it as the frozen
        ///     defaults the configuration loader starts from.
        /// </summary>
        public TConfig AddConnectorConfiguration<TConfig>(IConfiguration configuration)
            where TConfig : BaseConnectorConfiguration, new()
        {
            var connectorName = ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).ConnectorName;
            var config = new TConfig();
            services.AddRefusedConnectorSettings(configuration.BindConnectorConfiguration(config, connectorName));

            // Register as frozen startup defaults (NOT as a DI service consumers inject)
            services.AddSingleton<IConnectorRegistration<TConfig>>(
                new ConnectorRegistration<TConfig>(config, connectorName));

            return config;
        }

        /// <summary>
        ///     Registers a connector with its configuration, service, token provider and sync
        ///     executor. This is the preferred method for registering new connectors.
        /// </summary>
        /// <typeparam name="TConfig">Configuration type</typeparam>
        /// <typeparam name="TService">Connector service type</typeparam>
        /// <typeparam name="TTokenProvider">Token provider type</typeparam>
        /// <param name="configuration">Configuration</param>
        /// <param name="options">Connector options</param>
        /// <returns>
        ///     The bound configuration, so that a caller can tell an enabled connector from a
        ///     disabled one whose registrations were skipped.
        /// </returns>
        public TConfig AddConnector<TConfig, TService, TTokenProvider>(IConfiguration configuration,
            ConnectorOptions options)
            where TConfig : BaseConnectorConfiguration, new()
            where TService : class, IConnectorService<TConfig>
            where TTokenProvider : class
        {
            // Register configuration
            var config = services.AddConnectorConfiguration<TConfig>(configuration);

            // Skip registration if disabled
            if (!config.Enabled)
                return config;

            // Register server resolver
            services.AddSingleton<IConnectorServerResolver<TConfig>>(
                new ConnectorServerResolver<TConfig>(
                    options.ServerMapping,
                    options.GetServerRegion,
                    options.DefaultServer));

            // Register config loader
            services.AddScoped<IConnectorConfigurationLoader<TConfig>, ConnectorConfigurationLoader<TConfig>>();

            // Register token cache (shared singleton across all connectors)
            services.TryAddSingleton<IConnectorTokenCache, ConnectorTokenCache>();
            services.AddConnectorCacheInvalidator<IConnectorTokenCache>();

            // Register HttpClients WITHOUT BaseAddress (server resolved per-tenant at call time)
            services.AddHttpClient<TService>()
                .ConfigureConnectorClient(
                    null,
                    options.AdditionalHeaders,
                    options.UserAgent,
                    options.Timeout,
                    options.ConnectTimeout,
                    options.AddResilience
                );

            services.AddHttpClient<TTokenProvider>()
                .ConfigureConnectorClient(
                    null,
                    options.AdditionalHeaders,
                    options.UserAgent,
                    options.Timeout,
                    options.ConnectTimeout,
                    options.AddResilience
                );

            services.AddHttpClient(CredentialVerificationTokenProvider<TTokenProvider>.ClientName)
                .ConfigureConnectorClient(
                    null,
                    options.AdditionalHeaders,
                    options.UserAgent,
                    CredentialVerificationTokenProvider<TTokenProvider>.Timeout,
                    options.ConnectTimeout
                );

            services.AddConnectorTokenProvider<TTokenProvider>();
            services.AddScoped(sp => new CredentialVerificationTokenProvider<TTokenProvider>(
                ActivatorUtilities.CreateInstance<TTokenProvider>(
                    sp,
                    sp.GetRequiredService<IHttpClientFactory>()
                        .CreateClient(CredentialVerificationTokenProvider<TTokenProvider>.ClientName))));
            services.AddConnectorSyncExecutor<ConnectorSyncExecutor<TService, TConfig>>();

            return config;
        }

        /// <summary>
        ///     Registers a token provider as scoped, resolving the named HttpClient
        ///     from IHttpClientFactory and all other constructor dependencies from DI.
        ///     This replaces the manual factory lambda pattern used across connector installers.
        /// </summary>
        /// <typeparam name="TTokenProvider">Token provider type (must have a public constructor)</typeparam>
        public IServiceCollection AddConnectorTokenProvider<TTokenProvider>()
            where TTokenProvider : class
        {
            services.AddScoped(sp =>
            {
                var factory = sp.GetRequiredService<IHttpClientFactory>();
                var httpClient = factory.CreateClient(typeof(TTokenProvider).Name);
                return ActivatorUtilities.CreateInstance<TTokenProvider>(sp, httpClient);
            });

            return services;
        }

        /// <summary>
        ///     Registers a sync executor as a scoped IConnectorSyncExecutor.
        /// </summary>
        /// <typeparam name="TSyncExecutor">Sync executor type</typeparam>
        /// <exception cref="InvalidOperationException">
        ///     Another executor type already answers the same
        ///     <see cref="IConnectorSyncExecutor.ConnectorId"/>. A trigger resolves one executor per id
        ///     by enumeration order, so the collision would silently run one vendor's sync under the
        ///     other's trigger.
        /// </exception>
        public IServiceCollection AddConnectorSyncExecutor<TSyncExecutor>()
            where TSyncExecutor : class, IConnectorSyncExecutor, new()
        {
            var connectorId = new TSyncExecutor().ConnectorId;

            var clash = services.FirstOrDefault(descriptor =>
                descriptor.ServiceType == typeof(IConnectorSyncExecutor)
                && descriptor.ImplementationType is { } registered
                && registered != typeof(TSyncExecutor)
                && ConnectorIdOf(registered) == connectorId);

            if (clash is not null)
                throw new InvalidOperationException(
                    $"{typeof(TSyncExecutor).Name} and {clash.ImplementationType!.Name} both dispatch " +
                    $"on '{connectorId}'.");

            services.AddScoped<IConnectorSyncExecutor, TSyncExecutor>();
            return services;
        }

        /// <summary>
        ///     Registers a credential verifier as a scoped IConnectorCredentialVerifier.
        /// </summary>
        /// <typeparam name="TCredentialVerifier">Credential verifier type</typeparam>
        public IServiceCollection AddConnectorCredentialVerifier<TCredentialVerifier>()
            where TCredentialVerifier : class, IConnectorCredentialVerifier
        {
            services.AddScoped<IConnectorCredentialVerifier, TCredentialVerifier>();
            return services;
        }

        /// <summary>Registers a people reader as a scoped <see cref="IConnectorPeopleReader"/>.</summary>
        public IServiceCollection AddConnectorPeopleReader<TPeopleReader>()
            where TPeopleReader : class, IConnectorPeopleReader
        {
            services.AddScoped<IConnectorPeopleReader, TPeopleReader>();
            return services;
        }

        /// <summary>
        ///     Discovers and registers all connector services via assembly scanning.
        /// </summary>
        /// <param name="configuration">Application configuration</param>
        /// <param name="pollingService">
        ///     Optional open generic scheduled job over a connector's service and configuration
        ///     types — the API's <c>ConnectorBackgroundService&lt;TService, TConfig&gt;</c>.
        ///     Supplying it schedules every installed connector.
        /// </param>
        public IServiceCollection AddConnectors(
            IConfiguration configuration,
            Type? pollingService = null)
        {
            // Here as well as with each client, since the poller of a connector with no such client asks for it too.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(provider => new SourcePace(provider.GetRequiredService<TimeProvider>()));
            services.AddConnectorCacheInvalidator<SourcePace>();

            var connectorAssemblies = ConnectorAssemblies.Load();

            // Discover and invoke all IConnectorInstaller implementations
            foreach (var assembly in connectorAssemblies)
                foreach (var type in assembly.LoadableTypes())
                {
                    if (type.IsAbstract || type.IsInterface)
                        continue;

                    if (!typeof(IConnectorInstaller).IsAssignableFrom(type))
                        continue;

                    var installer = (IConnectorInstaller)Activator.CreateInstance(type)!;
                    installer.Install(services, configuration);
                }

            if (pollingService is null)
                return services;

            void AddPollerIfEnabled(Type poller, Type configType)
            {
                var connectorName = ConnectorRegistrationAttribute.DeclaredOn(configType).ConnectorName;

                if (configuration.ConnectorEnabled(connectorName) ?? true)
                    services.TryAddEnumerable(
                        ServiceDescriptor.Singleton(typeof(IScheduledJob), poller));
            }

            // Connectors that need more than polling — a realtime listener — subclass the poller and
            // are registered as written; their configuration types then stand the generic down below.
            var scheduled = new HashSet<Type>();

            // The abstract half of the poller pair. A subclass that stops there is reached by neither
            // registration path, so it fails startup rather than leaving its connector polled by the
            // generic without the overrides it declares.
            var pollerBase = pollingService.BaseType is { IsGenericType: true } abstractBase
                ? abstractBase.GetGenericTypeDefinition()
                : null;

            foreach (var candidate in pollingService.Assembly.GetTypes())
            {
                if (candidate is not { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false })
                    continue;

                if (ClosedFormOf(candidate, pollingService) is not { } closed)
                {
                    if (pollerBase is not null && ClosedFormOf(candidate, pollerBase) is not null)
                        throw new InvalidOperationException(
                            $"{candidate.Name} derives from {pollerBase.Name} without closing " +
                            $"{pollingService.Name}, so no registration reaches it.");

                    continue;
                }

                var configType = closed.GetGenericArguments()[1];
                scheduled.Add(configType);
                AddPollerIfEnabled(candidate, configType);
            }

            var executors = services
                .Where(descriptor => descriptor.ServiceType == typeof(IConnectorSyncExecutor))
                .Select(descriptor => descriptor.ImplementationType)
                .ToList();

            foreach (var executor in executors)
            {
                var closed = ClosedFormOf(executor, typeof(ConnectorSyncExecutor<,>))
                    ?? throw new InvalidOperationException(
                        $"{executor?.Name ?? "A factory-registered sync executor"} does not derive from " +
                        "ConnectorSyncExecutor<TService, TConfig>, so the connector service and " +
                        "configuration types to poll cannot be read from it.");

                var arguments = closed.GetGenericArguments();
                if (!scheduled.Add(arguments[1]))
                    continue;

                AddPollerIfEnabled(pollingService.MakeGenericType(arguments), arguments[1]);
            }

            return services;
        }
    }

    /// <summary>
    ///     The closed <paramref name="openGeneric"/> in <paramref name="type"/>'s inheritance chain,
    ///     or <c>null</c> when it derives from no such thing.
    /// </summary>
    private static Type? ClosedFormOf(Type? type, Type openGeneric)
    {
        for (var current = type; current is not null; current = current.BaseType)
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openGeneric)
                return current;

        return null;
    }

    private static string? ConnectorIdOf(Type executorType) =>
        executorType.GetConstructor(Type.EmptyTypes) is null
            ? null
            : ((IConnectorSyncExecutor)Activator.CreateInstance(executorType)!).ConnectorId;
}
