using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>Of two acceptances of one compression low at once, the one that is stored keeps its span.</summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class CompressionLowAcceptanceIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task AnAcceptanceThatComesSecondLeavesTheSpanOfTheFirst()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeMilliseconds();
        var suggestion = await WithTenantScopeAsync(services =>
            services.GetRequiredService<ICompressionLowRepository>().CreateAsync(new CompressionLowSuggestion
            {
                StartMills = start,
                EndMills = start + 20 * 60 * 1000,
                Confidence = 0.8,
                Status = CompressionLowStatus.Pending,
                NightOf = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            }));
        var accepted = await WithTenantScopeAsync(services => AcceptAsync(services, suggestion));

        // The second acceptance read the suggestion while it was still pending.
        await FluentActions.Awaiting(() => WithTenantScopeAsync(services =>
        {
            var stored = services.GetRequiredService<ICompressionLowRepository>();
            var stale = new Mock<ICompressionLowRepository>();
            stale.Setup(r => r.GetByIdAsync(suggestion.Id, It.IsAny<CancellationToken>())).ReturnsAsync(suggestion);
            stale.Setup(r => r.TryReviewAsync(It.IsAny<CompressionLowSuggestion>(), It.IsAny<CancellationToken>()))
                .Returns((CompressionLowSuggestion s, CancellationToken ct) => stored.TryReviewAsync(s, ct));
            return AcceptAsync(services, suggestion, stale.Object);
        })).Should().ThrowAsync<InvalidOperationException>();

        var (review, span) = await WithTenantScopeAsync(async services => (
            await services.GetRequiredService<ICompressionLowRepository>().GetByIdAsync(suggestion.Id),
            await services.GetRequiredService<IStateSpanService>().GetStateSpanByIdAsync(accepted.Id!)));
        review!.Status.Should().Be(CompressionLowStatus.Accepted);
        review.StateSpanId.ToString().Should().Be(accepted.Id);
        span.Should().NotBeNull();
    }

    private static Task<StateSpan> AcceptAsync(
        IServiceProvider services, CompressionLowSuggestion suggestion, params object[] replaced) =>
        ActivatorUtilities.CreateInstance<CompressionLowService>(services, replaced)
            .AcceptSuggestionAsync(suggestion.Id, suggestion.StartMills, suggestion.EndMills);
}
