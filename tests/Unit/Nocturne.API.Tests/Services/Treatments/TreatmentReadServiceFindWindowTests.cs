using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// <see cref="TreatmentReadService"/> under the legacy 4-day default window a v1 treatment find with
/// field filters carries (<see cref="LegacyFindDateWindow"/>).
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentReadServiceFindWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly long WindowStartMills = Now.AddDays(-4).ToUnixTimeMilliseconds();

    [Fact]
    public async Task ReadService_PushesWindowDownToProjection()
    {
        var projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
        projection.SetupWindowRead(Array.Empty<Treatment>());

        await NewReadService(projection.Object, NullLogger<TreatmentReadService>.Instance).QueryAsync(
            new TreatmentQuery
            {
                Find = LegacyFindDateWindow.Apply("find[id][$eq]=abc", Now),
                Count = int.MaxValue,
            });

        projection.VerifyWindowRead(
            range => range.From == WindowStartMills.ToUtcDateTime() && range.To is null,
            Times.AtLeastOnce());
    }

    [Fact]
    public async Task FilteredCount_CoversTheWindowWhateverTheFetchCapOfAList()
    {
        var projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
        projection.SetupMatchingCount(
            [.. Enumerable.Range(0, 7).Select(i => new Treatment
            {
                EventType = "Note", Mills = Now.AddMinutes(-i).ToUnixTimeMilliseconds(), CreatedAt = Now.AddMinutes(-i).ToString("O"),
            })], includeDeleted: false);
        var service = NewReadService(projection.Object, NullLogger<TreatmentReadService>.Instance);
        service.MaxFilterFetch = 3;

        var count = await service.CountAsync(LegacyFindDateWindow.Apply("find[eventType]=Note", Now));

        count.Should().Be(7);
        projection.Verify(p => p.CountMatchingTreatmentsAsync(
            WindowStartMills.ToUtcDateTime(), null, false, It.IsAny<Func<Treatment, bool>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static TreatmentReadService NewReadService(
        IV4ToLegacyProjectionService projection, ILogger<TreatmentReadService> logger) =>
        new(
            projection,
            Mock.Of<ITreatmentDecomposer>(),
            TestLegacyRepositories.Of(),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            logger);
}
