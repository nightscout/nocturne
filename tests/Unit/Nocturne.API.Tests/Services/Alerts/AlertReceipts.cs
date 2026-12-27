using Nocturne.API.Services.Alerts;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Alerts;

internal static class AlertReceipts
{
    public static AlertReceiptService Over(INocturneDbContextFactory contexts, TimeProvider? time = null) =>
        new(contexts, new OAuthGrantRepository(contexts), time ?? TimeProvider.System);
}
