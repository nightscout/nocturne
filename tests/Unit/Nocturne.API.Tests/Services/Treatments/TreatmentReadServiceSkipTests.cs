using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary><see cref="TreatmentReadService.MaxSkip"/>: how deep a page of treatments may start.</summary>
[Trait("Category", "Unit")]
public class TreatmentReadServiceSkipTests
{
    private readonly Mock<IV4ToLegacyProjectionService> _projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
    private readonly TreatmentReadService _service;

    public TreatmentReadServiceSkipTests()
    {
        _projection
            .Setup(p => p.GetProjectedTreatmentsAsync(It.IsAny<LegacyTreatmentRange>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _service = new TreatmentReadService(
            _projection.Object, Mock.Of<ITreatmentDecomposer>(), TestLegacyRepositories.Of(), Mock.Of<IStateSpanService>(),
            new NothingSentRecords(), NullLogger<TreatmentReadService>.Instance);
    }

    [Fact]
    public async Task The_deepest_page_is_read()
    {
        await _service.QueryAsync(new TreatmentQuery { Count = 100, Skip = TreatmentReadService.MaxSkip });

        _projection.Verify(p => p.GetProjectedTreatmentsAsync(
            It.Is<LegacyTreatmentRange>(r => r.Limit == TreatmentReadService.MaxSkip + 100), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_deeper_page_is_refused_with_the_other_way_to_read_it()
    {
        var read = () => _service.QueryAsync(new TreatmentQuery { Count = 100, Skip = TreatmentReadService.MaxSkip + 1 });

        (await read.Should().ThrowAsync<InputRefusedException>()).Which.Message.Should().Contain("created_at");
    }
}
