using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Profiles.Resolvers;

namespace Nocturne.API.Tests.Services.Alerts;

internal static class DoNotDisturbNows
{
    public static DoNotDisturbNow Over(
        ITenantAlertSettingsRepository settings,
        IDndWindowRepository windows,
        ITherapySettingsResolver? therapySettings = null) =>
        new(settings, windows, therapySettings ?? Mock.Of<ITherapySettingsResolver>(), NullLogger<DoNotDisturbNow>.Instance);
}
