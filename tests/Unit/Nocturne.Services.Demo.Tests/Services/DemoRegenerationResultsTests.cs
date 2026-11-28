using FluentAssertions;
using Microsoft.AspNetCore.Http.HttpResults;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.Services.Demo.Tests.Services;

public class DemoRegenerationResultsTests
{
    private static readonly object Body = new { message = "done" };

    [Fact]
    public void A_regeneration_that_finished_answers_200_with_the_endpoint_body()
    {
        var result = DemoRegenerationResults.For(DemoRegeneration.Regenerated, () => Body);

        result.Should().BeOfType<Ok<object>>().Which.Value.Should().BeSameAs(Body);
    }

    [Theory]
    [InlineData(DemoRegeneration.ResetFailed, "reset")]
    [InlineData(DemoRegeneration.SeedFailed, "seeding")]
    public void A_regeneration_that_failed_answers_a_problem_naming_the_failed_step(
        DemoRegeneration outcome, string step)
    {
        var bodyBuilt = false;

        var result = DemoRegenerationResults.For(outcome, () =>
        {
            bodyBuilt = true;
            return Body;
        });

        var problem = result.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(502);
        problem.ProblemDetails.Detail.Should().Contain(step);
        bodyBuilt.Should().BeFalse();
    }

    [Fact]
    public void A_reset_failure_and_a_seed_failure_are_told_apart()
    {
        var reset = (ProblemHttpResult)DemoRegenerationResults.For(DemoRegeneration.ResetFailed, () => Body);
        var seed = (ProblemHttpResult)DemoRegenerationResults.For(DemoRegeneration.SeedFailed, () => Body);

        reset.ProblemDetails.Detail.Should().NotContain("seeding").And.NotBe(seed.ProblemDetails.Detail);
        seed.ProblemDetails.Detail.Should().NotContain("reset failed");
    }
}
