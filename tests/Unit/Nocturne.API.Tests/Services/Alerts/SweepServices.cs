using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The services <see cref="AlertSweepJob"/> resolves around the passes a test drives. A test
/// registers what it drives, and this fills in the rest with quiet doubles; a service the sweep
/// gains is added here once.
/// </summary>
internal static class SweepServices
{
    /// <summary>
    /// Adds a double for each sweep service the collection does not already register: the notices
    /// with nothing to report, a supersession, a repeat and a muted alert check that find nothing, members and
    /// a store and channels that a test with no member channel never reads, Nocturne Relay off with no
    /// fallback channels, a rule gate and decisions of its own, a settable tenant and the scope's audit context.
    /// </summary>
    public static IServiceCollection AddSweepServices(this IServiceCollection services)
    {
        services.TryAddSingleton(Mock.Of<IUnevaluableRuleNotice>());
        services.TryAddSingleton(NoHeldRules.Notice());
        services.TryAddSingleton(Mock.Of<IClockAnomalyNotice>());
        services.TryAddSingleton(Mock.Of<IAlertChannelNotice>());
        services.TryAddSingleton(Mock.Of<IAlertSupersessionCheck>());
        services.TryAddScoped<AlertRuleRetirement>();
        services.TryAddScoped<IAlertSupersessionReader, StoredSupersession>();
        services.TryAddSingleton(Mock.Of<IAlertRepeatCheck>());
        services.TryAddSingleton(Mock.Of<IMutedAlertCheck>());
        services.TryAddSingleton(Mock.Of<IChatRetryCheck>());
        services.TryAddSingleton(Mock.Of<IRelayNoticeOutbox>());
        services.TryAddSingleton(Mock.Of<IAcknowledgementEndedHandler>());
        services.TryAddSingleton(Mock.Of<ITenantMembershipRepository>());
        services.TryAddSingleton(Mock.Of<IAlertRuleRepository>(r =>
            r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())
            == Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>>(
                new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>())));
        services.TryAddSingleton(Mock.Of<INocturneDbContextFactory>());
        services.TryAddSingleton<IRelayChannelGate>(TestRelayGate.Off);
        services.TryAddSingleton(Mock.Of<IRelayFallbackChannels>());
        services.TryAddSingleton(Mock.Of<IRuleScopeClassifier>());
        services.TryAddSingleton<RelayDeliveryWatch>();
        services.TryAddSingleton<AlertRuleEvaluationGate>();
        services.TryAddSingleton(sp => new AlertRuleDecisions(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.TryAddScoped<IAuditContext, AuditContext>();
        services.TryAddSingleton(_ => Lifecycles.Engine());
        return services;
    }
}
