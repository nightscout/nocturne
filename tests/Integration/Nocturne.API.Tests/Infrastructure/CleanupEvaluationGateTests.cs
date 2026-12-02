using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

public class CleanupEvaluationGateTests
{
    [Fact]
    public async Task A_cleanup_runs_only_after_the_evaluations_running_have_ended()
    {
        var gate = new CleanupEvaluationGate();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var evaluation = gate.RunAsync(() => release.Task);
        var cleaned = false;

        var cleanup = gate.ExcludingAsync(() =>
        {
            cleaned = true;
            return Task.CompletedTask;
        });

        cleaned.Should().BeFalse("an evaluation is still running");
        gate.Closed.Should().BeTrue();
        release.SetResult(true);
        (await evaluation).Should().BeTrue();
        await cleanup;
        cleaned.Should().BeTrue();
        gate.Closed.Should().BeFalse();
    }

    [Fact]
    public async Task An_evaluation_that_starts_during_a_cleanup_waits_until_the_cleanup_ends()
    {
        var gate = new CleanupEvaluationGate();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = gate.ExcludingAsync(() => release.Task);
        var evaluated = false;

        var evaluation = gate.RunAsync(() =>
        {
            evaluated = true;
            return Task.FromResult(true);
        });

        evaluated.Should().BeFalse("the cleanup still holds the gate");
        evaluation.IsCompleted.Should().BeFalse();
        release.SetResult();
        await cleanup;
        (await evaluation).Should().BeTrue();
        evaluated.Should().BeTrue();
    }

    [Fact]
    public async Task An_evaluation_that_fails_still_lets_the_next_cleanup_run()
    {
        var gate = new CleanupEvaluationGate();

        var failed = () => gate.RunAsync<bool>(() => throw new InvalidOperationException("evaluation failed"));
        await failed.Should().ThrowAsync<InvalidOperationException>();

        var cleaned = false;
        await gate.ExcludingAsync(() =>
        {
            cleaned = true;
            return Task.CompletedTask;
        });
        cleaned.Should().BeTrue();
    }

    [Fact]
    public async Task A_second_cleanup_while_one_holds_the_gate_fails_instead_of_stranding_evaluations()
    {
        var gate = new CleanupEvaluationGate();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.ExcludingAsync(() => release.Task);

        var second = () => gate.ExcludingAsync(() => Task.CompletedTask);

        await second.Should().ThrowAsync<InvalidOperationException>();
        release.SetResult();
        await first;
        gate.Closed.Should().BeFalse();
    }
}
