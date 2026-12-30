using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// A dated suspend or resume a decomposer read from one of its records, which <see cref="PumpSuspensionFold"/>
/// folds. What one kind of record knows more of than another is a property here, so the fold never asks which
/// source sent it.
/// </summary>
/// <remarks>A class, not a record: a decomposer finds the record of a transition by its instance.</remarks>
internal abstract class PumpTransition(PumpModeSpanClock.Transition clock)
{
    public PumpModeSpanClock.Transition Clock { get; } = clock;

    public DateTime At => Clock.At;

    /// <summary>A record that says the pump stopped delivering.</summary>
    internal sealed class Suspend(PumpModeSpanClock.Transition clock) : PumpTransition(clock)
    {
        /// <summary>The key of the span it opens (<see cref="PumpSuspensionSpanKeys"/>).</summary>
        public required string Key { get; init; }

        /// <summary>The source of the span it opens.</summary>
        public required string? Source { get; init; }

        /// <summary>When the span it opens is taken to have arrived: when the server stored its record.</summary>
        public required DateTime? ArrivedAt { get; init; }

        /// <summary>
        /// Whether the record repeats the pump's state rather than reporting a new suspension, so an open suspension
        /// already says what it says.
        /// </summary>
        public bool RepeatsAState { get; init; }

        /// <summary>Whether the record can be edited in place, so its span is written again while it is open.</summary>
        public bool MayMove { get; init; }

        /// <summary>Whether a span already stored for it keeps its source, as an edit of its record leaves it.</summary>
        public bool KeepsStoredSource { get; init; }

        /// <summary>
        /// Whether it opens a span only when it is dated, and the span starts, inside what this fold cut from a
        /// suspension: a stored suspend whose span is not stored, since that suspension covered it when it was folded.
        /// </summary>
        public bool OnlyInsideACut { get; init; }

        /// <summary>
        /// Whether it is a stored record folded again because one of the upload is now its prior
        /// (<see cref="PumpFoldSuccessors"/>). When a suspension this fold cut covered it
        /// (<see cref="PumpSuspensionEnds.CoveredByACut"/>), its span starts inside the cut too.
        /// </summary>
        public bool FoldedAgain { get; init; }

        /// <summary>
        /// Of a record that repeats a suspension that expired, the end of that one. It opens only while the latest
        /// suspension before it has that end, which what a resume leaves of the expired one keeps
        /// (<see cref="ExpiredSuspensions"/>).
        /// </summary>
        public DateTime? AfterExpiry { get; init; }
    }

    /// <summary>A record that says the pump delivers.</summary>
    internal sealed class Resume(PumpModeSpanClock.Transition clock) : PumpTransition(clock)
    {
        /// <summary>
        /// The suspend the source reported last before it, when its records say so. A resume that finds no suspension
        /// to end then opens one from there.
        /// </summary>
        public Suspend? Prior { get; init; }
    }
}

/// <summary>A suspension <paramref name="By"/>, dated inside it, cuts.</summary>
internal sealed record PumpSuspensionCut(PumpTransition.Resume By, StateSpan Suspension)
{
    /// <summary>The end a record gave the suspension.</summary>
    public DateTime Until { get; } = Suspension.EndTimestamp!.Value;
}

/// <summary>What <see cref="IPumpTransitionRecords.SuspendsInsideAsync"/> reads.</summary>
/// <param name="Reopened">The stored suspends that open again.</param>
/// <param name="SpanDeleted">The suspends of the batch it was asked about whose span a person deleted.</param>
/// <param name="Moved">The spans it was asked about that start later than their own suspend.</param>
internal sealed record SuspendsInsideCuts(
    IReadOnlyCollection<PumpTransition.Suspend> Reopened, IReadOnlySet<PumpTransition.Suspend> SpanDeleted,
    IReadOnlyCollection<StateSpan> Moved)
{
    public static SuspendsInsideCuts None { get; } = new([], new HashSet<PumpTransition.Suspend>(), []);
}

/// <summary>
/// The stored suspends and resumes around the transitions a decomposer folds, from the table it keeps its records in.
/// </summary>
internal interface IPumpTransitionRecords
{
    /// <summary>The stored resumes already read, the batch's among them.</summary>
    IReadOnlyCollection<PumpModeSpanClock.Transition> Resumes { get; }

    /// <summary>When the stored suspends already read, the batch's among them, are dated.</summary>
    IReadOnlyCollection<DateTime> Suspends { get; }

    /// <summary>The runs of suspended statuses around the transitions that a resume event is dated inside.</summary>
    IReadOnlyCollection<ResumedRun> ResumedRuns { get; }

    /// <summary>
    /// The suspensions a status ended that a resume event of the batch is dated inside, and no person set the end of. The
    /// resume cuts them; nothing else reads their end as a record's.
    /// </summary>
    IReadOnlySet<StateSpan> EndedByAStatus { get; }

    /// <summary>
    /// The spans ended at their own start because their status repeated a suspension
    /// (<see cref="PumpSuspensionFold.EndRepeated"/>), of the suspends of the batch, which repeat none now. They open again.
    /// </summary>
    IReadOnlySet<StateSpan> Repeated { get; }

    /// <summary>
    /// The first stored resume after each of <paramref name="inside"/>, transitions dated inside an ended suspension:
    /// the one that ended that suspension when a resume did, or the resume of a suspend dated inside it. Also the
    /// first after each of <paramref name="movedStarts"/>, in the same read: where a suspension starts that may have been
    /// moved past the one a transition is inside, or just before that, to find a resume dated there.
    /// </summary>
    Task<IReadOnlyCollection<PumpModeSpanClock.Transition>> ResumesAfterAsync(
        IReadOnlyCollection<PumpTransition> inside, IReadOnlyCollection<DateTime> movedStarts, CancellationToken ct);

    /// <summary>
    /// The stored suspends outside the batch dated from each resume of <paramref name="cuts"/> to before the end of the
    /// suspension it cuts, each <see cref="PumpTransition.Suspend.OnlyInsideACut"/>, less those whose span is stored or
    /// a person deleted. None when the decomposer folds the stored record after a resume again anyway. The same lookup
    /// says which of <paramref name="unheld"/>, suspends of the batch, have a deleted span, so it costs no read of its
    /// own; it names none when no stored suspend is inside, since none is then hidden. Of
    /// <paramref name="startingAtACutEnd"/>, the suspensions that start where a cut one ended, those whose own suspend
    /// is dated earlier are <see cref="SuspendsInsideCuts.Moved"/>: the stored suspends dated inside them are read too,
    /// and their own suspend opens again when it is dated inside the cut.
    /// </summary>
    Task<SuspendsInsideCuts> SuspendsInsideAsync(
        IReadOnlyCollection<PumpSuspensionCut> cuts, IReadOnlyCollection<StateSpan> startingAtACutEnd,
        IReadOnlyCollection<PumpTransition.Suspend> unheld, CancellationToken ct);

    /// <summary>
    /// Those of <paramref name="spans"/>, ended suspensions that start at a resume and a suspend of the batch is dated
    /// inside, that start later than their own suspend (<see cref="PumpSuspensionEnds.StartPastEnded"/>).
    /// </summary>
    Task<IReadOnlyCollection<StateSpan>> MovedAsync(IReadOnlyCollection<StateSpan> spans, CancellationToken ct);

    /// <summary>
    /// The stored resume that ends the suspension <paramref name="suspend"/> opens when no other record would: the
    /// first after it, when the stored record next after it is a suspend with no span to end it, or, of a status, when a
    /// person deleted its span, it is dated past the end of a suspension the fold cuts, or a resume event ended its run.
    /// </summary>
    PumpModeSpanClock.Transition? StoredResumeOf(PumpTransition.Suspend suspend);

    /// <summary>
    /// Those of <paramref name="resumes"/> whose <see cref="PumpTransition.Resume.Prior"/> repeats a suspension a person
    /// deleted, or edited and that has ended, once the prior had arrived: the resume writes none for it.
    /// </summary>
    Task<IReadOnlySet<PumpTransition.Resume>> WithCorrectedPriorAsync(
        IReadOnlyCollection<PumpTransition.Resume> resumes, CancellationToken ct);

    /// <summary>Those of <paramref name="suspends"/>, of the batch, whose span a person deleted, so the store refuses it.</summary>
    Task<IReadOnlySet<PumpTransition.Suspend>> WithDeletedSpanAsync(
        IReadOnlyCollection<PumpTransition.Suspend> suspends, CancellationToken ct);
}
