using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Relay;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.SetupHub;

internal static class AlertDeliveryChecks
{
    public static AlertDeliveryCheck Over(
        INocturneDbContextFactory contexts, IRelayChannelGate? relay = null, ITenantMembershipRepository? members = null) =>
        new(
            contexts,
            new TenantRepository(contexts),
            new AlertRuleRepository(contexts, TimeProvider.System),
            members ?? new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            relay ?? TestRelayGate.Off,
            TimeProvider.System,
            NullLogger<AlertDeliveryCheck>.Instance);
}
