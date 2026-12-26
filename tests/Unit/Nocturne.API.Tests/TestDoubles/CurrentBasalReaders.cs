using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.TestDoubles;

internal static class CurrentBasalReaders
{
    /// <summary>The current basal over the stores of <paramref name="delivery"/>, with no loop cycles unless <paramref name="aps"/> holds some.</summary>
    public static CurrentBasalReader Over(
        InsulinDeliveryReader delivery, IApsSnapshotRepository? aps = null, bool isShare = false,
        ICategoryReadContext? reads = null, TimeProvider? time = null) =>
        new(
            delivery,
            aps ?? Mock.Of<IApsSnapshotRepository>(),
            reads ?? Mock.Of<ICategoryReadContext>(c => c.IsShare == isShare),
            time ?? TimeProvider.System,
            NullLogger<CurrentBasalReader>.Instance);
}
