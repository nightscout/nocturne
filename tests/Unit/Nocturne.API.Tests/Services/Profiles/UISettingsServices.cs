using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// A <see cref="UISettingsService"/> for a resolved tenant, whose tracker step goes to
/// <paramref name="sensorSessions"/> when a test names one.
/// </summary>
internal static class UISettingsServices
{
    internal static readonly TenantContext Tenant = new(
        Guid.Parse("44444444-4444-4444-4444-444444444444"), "test", "Test", IsActive: true, IsDemo: false);

    internal static UISettingsService New(
        INocturneDbContextFactory contexts,
        ISensorSessionInferenceRunner? sensorSessions = null,
        ILogger<UISettingsService>? logger = null)
        => new(
            contexts,
            logger ?? NullLogger<UISettingsService>.Instance,
            sensorSessions ?? Mock.Of<ISensorSessionInferenceRunner>(),
            Mock.Of<ITenantAccessor>(t => t.Context == Tenant));
}
