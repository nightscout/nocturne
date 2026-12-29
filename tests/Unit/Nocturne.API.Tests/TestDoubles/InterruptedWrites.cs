using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A point of a write at which another one can run.</summary>
internal enum WriteStep
{
    /// <summary>It has begun, and stored nothing.</summary>
    BeforeItIsStored,

    /// <summary>Its row is stored, and not linked.</summary>
    BeforeTheLink,

    /// <summary>Its row is linked, and no event of it is sent.</summary>
    BeforeTheEvent,

    /// <summary>Its V4 events are sent, and its treatments are read back and not yet compared with what clients were told.</summary>
    AfterTheReadBack,

    /// <summary>What its treatment event sends is decided, and not sent.</summary>
    BeforeTheSend,

    /// <summary>Clients have what its treatment event sends, and the write does not know it yet.</summary>
    OnceClientsHaveIt,

    /// <summary>It found another write, and has read what reads serve now and not sent it.</summary>
    AfterTheCorrectionRead,
}

/// <summary>
/// What another request does while a write is at <paramref name="Step"/>, once; of a write of several models, the
/// one of <paramref name="Model"/>.
/// </summary>
internal sealed record Between(WriteStep Step, Func<Task> Act, Type? Model = null)
{
    private bool _done;

    /// <summary>What another request does after this one, at a step of its own.</summary>
    public Between? Next { get; init; }

    public async Task ReachedAsync(WriteStep step)
    {
        if (_done && Next is not null)
            await Next.ReachedAsync(step);
        if (step != Step || _done)
            return;
        _done = true;
        Task act;
        // Another request holds none of this one's ambient state.
        using (ExecutionContext.SuppressFlow())
            act = Task.Run(Act);
        await act;
    }
}

/// <summary>Stands between a write's commit and its links.</summary>
internal sealed class InterruptedLinker(IDuplicateLinker linker, Between? between) : IDuplicateLinker
{
    public async Task<DeduplicationBatchResult> DeduplicateBatchAsync(
        RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default)
    {
        if (between is not null)
            await between.ReachedAsync(WriteStep.BeforeTheLink);
        return await linker.DeduplicateBatchAsync(recordType, records, ct);
    }

    public Task<DeduplicationBatchResult> RelinkAsync(
        RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default) =>
        linker.RelinkAsync(recordType, records, ct);
}

/// <summary>Stands between a write's links and its events. Register it before the subscribers that announce.</summary>
internal sealed class InterruptedAnnouncement(Between? between) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct) =>
        between is not null && batch.Changes.Any(change =>
            change.Created.Count + change.Updated.Count > 0 && (between.Model is null || between.Model == change.RecordType))
            ? between.ReachedAsync(WriteStep.BeforeTheEvent)
            : Task.CompletedTask;
}
