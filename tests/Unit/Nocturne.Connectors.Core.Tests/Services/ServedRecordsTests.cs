using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// The questions a pull asks its source about a stored record: each once for a record in a scope, whatever the answer, and none outside the scope, for a flow that outlives it too.
/// </summary>
public class ServedRecordsTests
{
    private static StoredMealCarbs Carbs() =>
        new("carbs-1", Guid.CreateVersion7(), new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc), true, new Treatment { Id = "meal-1" });

    [Fact]
    public async Task With_no_scope_open_no_carbs_are_served() =>
        (await ServedRecords.StillServedAsync(Carbs(), CancellationToken.None)).Should().BeFalse();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_source_is_asked_once_for_each_record(bool served)
    {
        var asked = new List<Guid>();
        var (first, second) = (Carbs(), Carbs());
        using var scope = ServedRecords.Open((carbs, _) =>
        {
            asked.Add(carbs.RecordId);
            return Task.FromResult(served);
        });

        foreach (var carbs in new[] { first, second, first })
            (await ServedRecords.StillServedAsync(carbs, CancellationToken.None)).Should().Be(served);

        asked.Should().Equal(first.RecordId, second.RecordId);
    }

    /// <summary>What still holds the carbs of a meal is not what still holds a copy, so neither answer stands for the other.</summary>
    [Fact]
    public async Task One_record_asked_for_as_meal_carbs_and_as_a_copy_is_two_questions()
    {
        var carbs = Carbs();
        var copy = new StoredCopy(carbs.LegacyId, carbs.RecordId, carbs.At, _ => true, carbs.Meal);
        using var scope = ServedRecords.Open((record, _) => Task.FromResult(record is StoredCopy));

        (await ServedRecords.StillServedAsync(carbs, CancellationToken.None)).Should().BeFalse();
        (await ServedRecords.StillServedAsync(copy, CancellationToken.None)).Should().BeTrue();
    }

    /// <summary>A copy can be older than one name and newer than another, so the answer for one name is none for the other.</summary>
    [Fact]
    public async Task One_record_asked_for_by_two_older_names_is_two_questions()
    {
        var record = Carbs();
        OutdatedCopy By(string name) => new(record.LegacyId, record.RecordId, record.At, name, _ => true, record.Meal);
        var asked = new List<string?>();
        using var scope = ServedRecords.Open((question, _) =>
        {
            asked.Add(question.AskedAs);
            return Task.FromResult(question.AskedAs == "oldest");
        });

        foreach (var (name, served) in new[] { ("older", false), ("oldest", true), ("older", false) })
            (await ServedRecords.StillServedAsync(By(name), CancellationToken.None)).Should().Be(served);

        asked.Should().Equal("older", "oldest");
    }

    [Fact]
    public void A_source_can_be_asked_only_while_the_scope_is_open()
    {
        ServedRecords.CanAsk.Should().BeFalse();
        using (ServedRecords.Open((_, _) => Task.FromResult(true)))
            ServedRecords.CanAsk.Should().BeTrue();
        ServedRecords.CanAsk.Should().BeFalse();
    }

    [Fact]
    public async Task A_source_that_did_not_answer_is_not_asked_again_in_the_scope()
    {
        var asked = 0;
        var carbs = Carbs();
        using var scope = ServedRecords.Open((_, _) =>
        {
            asked++;
            throw new RecordUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: true);
        });
        var ask = () => ServedRecords.StillServedAsync(carbs, CancellationToken.None);

        await ask.Should().ThrowAsync<RecordUnansweredException>();
        var again = await ask.Should().ThrowAsync<RecordUnansweredException>();
        again.Which.InnerException.Should().BeOfType<HttpRequestException>();

        asked.Should().Be(1);
    }

    /// <summary>What it answered before still stands.</summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task Only_a_source_that_did_not_respond_is_not_asked_about_other_records(bool responded, int expected)
    {
        var asked = 0;
        var answered = Carbs();
        using var scope = ServedRecords.Open((carbs, _) =>
        {
            asked++;
            return carbs == answered
                ? Task.FromResult(true)
                : throw new RecordUnansweredException(new HttpRequestException("no answer"), responded);
        });
        (await ServedRecords.StillServedAsync(answered, CancellationToken.None)).Should().BeTrue();

        for (var i = 0; i < 2; i++)
        {
            var other = () => ServedRecords.StillServedAsync(Carbs(), CancellationToken.None);
            (await other.Should().ThrowAsync<RecordUnansweredException>()).Which.SourceResponded.Should().Be(responded);
        }

        asked.Should().Be(expected);
        (await ServedRecords.StillServedAsync(answered, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_question_is_no_answer()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var carbs = Carbs();
        using var scope = ServedRecords.Open((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        });
        var cancelled = () => ServedRecords.StillServedAsync(carbs, cancellation.Token);

        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (await ServedRecords.StillServedAsync(carbs, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public void A_scope_inside_another_is_refused_and_one_after_it_is_not()
    {
        var openAndClose = () => ServedRecords.Open((_, _) => Task.FromResult(true)).Dispose();
        using (ServedRecords.Open((_, _) => Task.FromResult(true)))
            openAndClose.Should().Throw<InvalidOperationException>();

        openAndClose.Should().NotThrow();
    }

    [Fact]
    public async Task Work_that_outlives_the_scope_asks_nothing()
    {
        var closed = new TaskCompletionSource();
        Task<bool> outliving;
        using (ServedRecords.Open((_, _) => Task.FromResult(true)))
        {
            outliving = Task.Run(async () =>
            {
                await closed.Task;
                return await ServedRecords.StillServedAsync(Carbs(), CancellationToken.None);
            });
        }

        closed.SetResult();

        (await outliving).Should().BeFalse();
    }
}
