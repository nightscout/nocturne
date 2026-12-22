using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>Carbs stored apart from the bolus of their meal, which a pull now reads without carbs.</summary>
/// <param name="LegacyId">The legacy id the carbs are stored under.</param>
/// <param name="RecordId">The carbs' own id, which an earlier write-back may have sent them as.</param>
/// <param name="At">The time the carbs are stored at.</param>
/// <param name="HasCarbs">Whether the stored record has carbs, and not only fat or protein.</param>
/// <param name="Meal">The meal as the source served it.</param>
public sealed record StoredMealCarbs(string LegacyId, Guid RecordId, DateTime At, bool HasCarbs, Treatment Meal);

/// <summary>The source did not say whether it still holds the carbs of a meal, so the meal cannot be written.</summary>
/// <param name="inner">What went wrong.</param>
/// <param name="sourceResponded">
/// True when the source was read and what it served is no answer for these carbs. False when the read failed: no
/// response, an error status, or a body that could not be read. The source is then not asked about other carbs either.
/// </param>
public sealed class MealCarbsUnansweredException(Exception inner, bool sourceResponded)
    : Exception("The source did not say whether it still holds the carbs of a meal", inner)
{
    /// <summary>Whether the source was read; false when the read failed, also with an error the source sent.</summary>
    public bool SourceResponded { get; } = sourceResponded;
}

/// <summary>
/// Whether the source of a pull still holds the carbs of a meal it serves without them, for a batch that holds no
/// document of those carbs: the document may be in another batch of the pull, or at a time the pull does not read.
/// </summary>
/// <remarks>
/// Ambient so that the publisher, the service and the store between the connector and the batch do not each pass it
/// on. The connector's treatment sync opens it and disposes of it. What flows is the question to the source and the
/// answers it gave, one for each stored record, so a retry asks nothing again. Once a read of the source failed, every
/// record it has not answered for is unanswered without a request: each would cost the whole of its retries, and a few
/// use up the time a sync has. A scope inside another is an error. Work that outlives the scope reads none: disposing
/// closes the scope itself, not only the flow that opened it.
/// </remarks>
public static class ServedMealCarbs
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Opens the scope for the current flow until it is disposed.</summary>
    /// <param name="ask">
    /// Asks the source. It throws <see cref="MealCarbsUnansweredException"/> when the source does not answer.
    /// </param>
    /// <exception cref="InvalidOperationException">A scope is open.</exception>
    public static IDisposable Open(Func<StoredMealCarbs, CancellationToken, Task<bool>> ask)
    {
        if (Current.Value is { Closed: false })
            throw new InvalidOperationException("A pull is already asking its source about meal carbs.");

        return Current.Value = new Scope(ask);
    }

    /// <summary>Whether the source still holds <paramref name="carbs"/>; false with no scope open.</summary>
    /// <exception cref="MealCarbsUnansweredException">The source did not answer, now or earlier in the scope.</exception>
    public static Task<bool> StillServedAsync(StoredMealCarbs carbs, CancellationToken ct) =>
        Current.Value is { Closed: false } scope ? scope.AnswerAsync(carbs, ct) : Task.FromResult(false);

    private sealed class Scope(Func<StoredMealCarbs, CancellationToken, Task<bool>> ask) : IDisposable
    {
        private readonly Dictionary<Guid, (bool Served, MealCarbsUnansweredException? Unanswered)> _answers = [];
        private MealCarbsUnansweredException? _unresponsive;

        public bool Closed { get; private set; }

        public async Task<bool> AnswerAsync(StoredMealCarbs carbs, CancellationToken ct)
        {
            if (!_answers.TryGetValue(carbs.RecordId, out var answer))
            {
                if (_unresponsive is not null)
                    throw Again(_unresponsive);

                try
                {
                    answer = (await ask(carbs, ct), null);
                }
                catch (MealCarbsUnansweredException ex)
                {
                    answer = (false, ex);
                    if (!ex.SourceResponded)
                        _unresponsive = ex;
                }

                _answers[carbs.RecordId] = answer;
            }

            return answer.Unanswered is { } unanswered
                ? throw Again(unanswered)
                : answer.Served;
        }

        private static MealCarbsUnansweredException Again(MealCarbsUnansweredException unanswered) =>
            new(unanswered.InnerException!, unanswered.SourceResponded);

        public void Dispose() => Closed = true;
    }
}
