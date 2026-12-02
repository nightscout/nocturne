using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Keeps a test host's alert evaluations out of <see cref="ApiIntegrationTestFixture.CleanupDatabaseAsync"/>: the
/// cleanup waits for the evaluations running, and an evaluation that starts meanwhile waits for the cleanup.
/// </summary>
/// <remarks>
/// A write's evaluation runs after its response (<see cref="AlertFactEvaluationScheduler"/>), so it can outlive the
/// test that wrote. Its transition reads the rule and then the rule's tracker state in one transaction
/// (<see cref="ExcursionTransitionWriter"/>), while the cleanup's TRUNCATE locks the tracker state before the rule, and
/// no order of the table list is safe from every order an evaluation locks in
/// (<see cref="ApiIntegrationTestFixture.RemoveJobScheduler"/>).
/// </remarks>
internal sealed class CleanupEvaluationGate
{
    private readonly Lock _lock = new();
    private int _running;
    private TaskCompletionSource _idle = Completed();
    private TaskCompletionSource _open = Completed();

    /// <summary>Whether a cleanup holds the gate.</summary>
    public bool Closed
    {
        get
        {
            lock (_lock)
                return !_open.Task.IsCompleted;
        }
    }

    /// <summary>Sends every evaluation the host resolves through the gate.</summary>
    public void Install(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Scoped<ICanonicalAlertEvaluator>(sp =>
            new GatedEvaluator(ActivatorUtilities.CreateInstance<CanonicalAlertEvaluator>(sp), this)));

    /// <summary>Runs <paramref name="evaluation"/> once no cleanup holds the gate.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> evaluation)
    {
        while (true)
        {
            Task open;
            lock (_lock)
            {
                open = _open.Task;
                if (open.IsCompleted)
                {
                    if (_running++ == 0)
                        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                }
            }

            await open;
        }

        try
        {
            return await evaluation();
        }
        finally
        {
            lock (_lock)
            {
                if (--_running == 0)
                    _idle.SetResult();
            }
        }
    }

    /// <summary>Runs <paramref name="cleanup"/> once the evaluations running have ended, holding back any that start.</summary>
    public async Task ExcludingAsync(Func<Task> cleanup)
    {
        Task idle;
        lock (_lock)
        {
            if (!_open.Task.IsCompleted)
                throw new InvalidOperationException("A cleanup already holds the gate.");
            _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idle = _idle.Task;
        }

        try
        {
            await idle;
            await cleanup();
        }
        finally
        {
            lock (_lock)
                _open.SetResult();
        }
    }

    private static TaskCompletionSource Completed()
    {
        var completed = new TaskCompletionSource();
        completed.SetResult();
        return completed;
    }

    internal sealed class GatedEvaluator(ICanonicalAlertEvaluator inner, CleanupEvaluationGate gate) : ICanonicalAlertEvaluator
    {
        public Task<bool> EvaluateAsync(
            MovedFacts moved, ReadingReport report = ReadingReport.Here, CancellationToken ct = default) =>
            gate.RunAsync(() => inner.EvaluateAsync(moved, report, ct));
    }
}
