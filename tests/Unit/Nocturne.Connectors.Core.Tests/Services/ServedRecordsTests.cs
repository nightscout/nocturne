using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// The question a pull asks its source about the carbs of a meal: one for each stored record in a scope, whatever the
/// answer, and none outside the scope, for a flow that outlives it too.
/// </summary>
public class ServedMealCarbsTests
{
    private static StoredMealCarbs Carbs() =>
        new("carbs-1", Guid.CreateVersion7(), new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc), true, new Treatment { Id = "meal-1" });

    [Fact]
    public async Task With_no_scope_open_no_carbs_are_served() =>
        (await ServedMealCarbs.StillServedAsync(Carbs(), CancellationToken.None)).Should().BeFalse();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_source_is_asked_once_for_each_record(bool served)
    {
        var asked = new List<Guid>();
        var (first, second) = (Carbs(), Carbs());
        using var scope = ServedMealCarbs.Open((carbs, _) =>
        {
            asked.Add(carbs.RecordId);
            return Task.FromResult(served);
        });

        foreach (var carbs in new[] { first, second, first })
            (await ServedMealCarbs.StillServedAsync(carbs, CancellationToken.None)).Should().Be(served);

        asked.Should().Equal(first.RecordId, second.RecordId);
    }

    [Fact]
    public async Task A_source_that_did_not_answer_is_not_asked_again_in_the_scope()
    {
        var asked = 0;
        var carbs = Carbs();
        using var scope = ServedMealCarbs.Open((_, _) =>
        {
            asked++;
            throw new MealCarbsUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: true);
        });
        var ask = () => ServedMealCarbs.StillServedAsync(carbs, CancellationToken.None);

        await ask.Should().ThrowAsync<MealCarbsUnansweredException>();
        var again = await ask.Should().ThrowAsync<MealCarbsUnansweredException>();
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
        using var scope = ServedMealCarbs.Open((carbs, _) =>
        {
            asked++;
            return carbs == answered
                ? Task.FromResult(true)
                : throw new MealCarbsUnansweredException(new HttpRequestException("no answer"), responded);
        });
        (await ServedMealCarbs.StillServedAsync(answered, CancellationToken.None)).Should().BeTrue();

        for (var i = 0; i < 2; i++)
        {
            var other = () => ServedMealCarbs.StillServedAsync(Carbs(), CancellationToken.None);
            (await other.Should().ThrowAsync<MealCarbsUnansweredException>()).Which.SourceResponded.Should().Be(responded);
        }

        asked.Should().Be(expected);
        (await ServedMealCarbs.StillServedAsync(answered, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_question_is_no_answer()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var carbs = Carbs();
        using var scope = ServedMealCarbs.Open((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        });
        var cancelled = () => ServedMealCarbs.StillServedAsync(carbs, cancellation.Token);

        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (await ServedMealCarbs.StillServedAsync(carbs, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public void A_scope_inside_another_is_refused_and_one_after_it_is_not()
    {
        var openAndClose = () => ServedMealCarbs.Open((_, _) => Task.FromResult(true)).Dispose();
        using (ServedMealCarbs.Open((_, _) => Task.FromResult(true)))
            openAndClose.Should().Throw<InvalidOperationException>();

        openAndClose.Should().NotThrow();
    }

    [Fact]
    public async Task Work_that_outlives_the_scope_asks_nothing()
    {
        var closed = new TaskCompletionSource();
        Task<bool> outliving;
        using (ServedMealCarbs.Open((_, _) => Task.FromResult(true)))
        {
            outliving = Task.Run(async () =>
            {
                await closed.Task;
                return await ServedMealCarbs.StillServedAsync(Carbs(), CancellationToken.None);
            });
        }

        closed.SetResult();

        (await outliving).Should().BeFalse();
    }
}
