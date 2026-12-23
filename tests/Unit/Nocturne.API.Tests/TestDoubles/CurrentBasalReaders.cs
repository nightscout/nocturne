using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.TestDoubles;

internal static class CurrentBasalReaders
{
    /// <summary>The current basal over the stores of <paramref name="delivery"/>, with no loop cycles unless <paramref name="aps"/> holds some.</summary>
    public static CurrentBasalReader Over(
        InsulinDeliveryReader delivery, IApsSnapshotRepository? aps = null, bool isShare = false) =>
        new(
            delivery,
            aps ?? Mock.Of<IApsSnapshotRepository>(),
            Mock.Of<ICategoryReadContext>(c => c.IsShare == isShare),
            NullLogger<CurrentBasalReader>.Instance);
}
