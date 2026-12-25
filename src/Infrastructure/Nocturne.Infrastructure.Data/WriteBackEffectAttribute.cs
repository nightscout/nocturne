namespace Nocturne.Infrastructure.Data;

/// <summary>What a database step does to the rows write-back may already have sent to an upstream.</summary>
/// <remarks>
/// A step that is not a person's write emits no write-back event, so the upstream keeps the copy it was
/// sent until someone edits the record. That is deliberate: a pass that rewrites or removes rows is no person's
/// decision about the upstream record.
/// </remarks>
public enum WriteBackEffect
{
    /// <summary>
    /// No row write-back sent is written. The reason says why: only rows of sources that are never sent, only rows
    /// the step creates, or only rows removed that upstream never held.
    /// </summary>
    /// <remarks>
    /// A row that is not <c>written_live</c> and has no fingerprint was never sent. The food, profile and device status
    /// extras tables keep neither, but the id upstream accepted a document of Nocturne's under
    /// (<see cref="Entities.IWriteBackSentId"/>). A row without one may have been sent all the same, before the column
    /// was there or onto a document of another writer, unless the reason says why not.
    /// </remarks>
    TouchesNoSentRow,

    /// <summary>
    /// Rows write-back sent change here and the upstream keeps its copy. The fields are none of insulin, carbs,
    /// time, duration or rate: flags, provenance, links and the like.
    /// </summary>
    ChangesSentRowsLocally,

    /// <summary>
    /// Rows write-back sent change here and the upstream keeps its copy, and the change includes insulin, carbs,
    /// time, duration or rate. These are the steps a later outbox would send.
    /// </summary>
    ChangesSentDoseOrTimeLocally,

    /// <summary>
    /// The identity of rows write-back sent changes (<c>legacy_id</c>, <c>original_id</c>, a
    /// fingerprint or <c>write_back_sent_id</c>), and
    /// write-back still finds the upstream copy by the old identity.
    /// </summary>
    ChangesIdentityKeepingUpstreamResolvable,

    /// <summary>
    /// The identity of rows write-back may have sent changes and the old identity is not kept, so write-back can no
    /// longer find the upstream copy. This records a known gap, not a way out of the identity rule: the reason names
    /// what the step rewrites and cites the open issue (<c>#n</c>) that tracks it.
    /// </summary>
    LosesSentIdentity,
}

/// <summary>
/// Declares, on a migration, a scheduled job or a startup data pass that writes a table write-back sends,
/// what the step does to rows already sent (<see cref="WriteBackEffect"/>), with
/// <see cref="Reason"/>: which rows and fields, and for an identity change how the old identity stays resolvable.
/// </summary>
/// <remarks>
/// <c>WriteBackEffectDeclarationGuardTests</c> reads the declaration on a migration and
/// <c>WriteBackEffectJobGuardTests</c> on a job or data pass. A step that writes an identity column of
/// such a table is <see cref="WriteBackEffect.TouchesNoSentRow"/>,
/// <see cref="WriteBackEffect.ChangesIdentityKeepingUpstreamResolvable"/> or, for a known gap that cites its open
/// issue, <see cref="WriteBackEffect.LosesSentIdentity"/>, never a local change.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WriteBackEffectAttribute(WriteBackEffect effect, string reason) : Attribute
{
    public WriteBackEffect Effect { get; } = effect;

    public string Reason { get; } = reason;
}
