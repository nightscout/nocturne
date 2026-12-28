using System.Net.Http;
using System.Text.Json;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>One entry of a MyFitnessPal diary read.</summary>
/// <param name="ConsumedAt">The local time of day it was eaten, or null when MyFitnessPal names none.</param>
/// <param name="LastModifiedAt">When MyFitnessPal says it was last changed.</param>
/// <param name="Deleted">Whether MyFitnessPal reports it as deleted, with none of an entry's fields.</param>
/// <param name="SyncInfo">Whether MyFitnessPal says anything about how the entry was last changed.</param>
/// <param name="Carbs">Whether MyFitnessPal gives a carbs value for it.</param>
public sealed record MyFitnessPalDiaryEntry(
    string Id, string Date, string? ConsumedAt = null, string? LastModifiedAt = null, bool Deleted = false,
    bool SyncInfo = true, bool Carbs = true);

/// <summary>MyFitnessPal's mobile API serving a diary, page by page. It names no meal unless told to.</summary>
public static class MyFitnessPalDiary
{
    private const string Diary = "/graphql";

    /// <summary>How many diary pages were asked for.</summary>
    public static int PagesRead(FakeHttpHandler source) => source.CallsTo(Diary);

    /// <summary>A diary of one page.</summary>
    public static FakeHttpHandler Of(params MyFitnessPalDiaryEntry[] page) => OfPages([page]);

    /// <summary>A diary that answers with <paramref name="body"/> as it is.</summary>
    public static FakeHttpHandler Answering(string body) => Source([body]);

    /// <summary>A diary that ends after <paramref name="pages"/>.</summary>
    public static FakeHttpHandler OfPages(IReadOnlyList<MyFitnessPalDiaryEntry>[] pages) =>
        Source([.. pages.Select((page, i) => Page(page, i < pages.Length - 1 ? $"cursor-{i}" : null, i < pages.Length - 1))]);

    /// <summary>A diary read to its end more than once, that answers each read with the pages given for it.</summary>
    public static FakeHttpHandler OfReads(params IReadOnlyList<MyFitnessPalDiaryEntry>[][] reads) =>
        Source([.. reads.SelectMany(pages => pages.Select((page, i) =>
            Page(page, i < pages.Length - 1 ? $"cursor-{i}" : null, i < pages.Length - 1)))]);

    /// <summary>A diary that says it has a page before the last of <paramref name="pages"/>, which it repeats when asked.</summary>
    public static FakeHttpHandler WithMoreAfter(IReadOnlyList<MyFitnessPalDiaryEntry>[] pages) =>
        Source([.. pages.Select((page, i) => Page(page, $"cursor-{i}", hasPrevious: true))]);

    /// <summary>A diary of one page that says it has another and gives no cursor to it.</summary>
    public static FakeHttpHandler WithNoCursor(params MyFitnessPalDiaryEntry[] page) => WithNoCursorAfter([page]);

    /// <summary>A diary that says it has a page before the last of <paramref name="pages"/> and gives no cursor to it.</summary>
    public static FakeHttpHandler WithNoCursorAfter(IReadOnlyList<MyFitnessPalDiaryEntry>[] pages) =>
        Source([.. pages.Select((page, i) => Page(page, i < pages.Length - 1 ? $"cursor-{i}" : null, hasPrevious: true))]);

    /// <summary>
    /// <paramref name="source"/>, naming <paramref name="meal"/> for the one entry of <paramref name="date"/>.
    /// An entry's meal is found by its energy, so each has the same.
    /// </summary>
    public static FakeHttpHandler NamingMeal(this FakeHttpHandler source, string date, string meal) =>
        source.On($"/v2/diary?entry_date={date}", _ => FakeHttpHandler.Json(JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new
                {
                    type = "diary_meal",
                    date,
                    diary_meal = meal,
                    nutritional_contents = new { energy = new { unit = "calories", value = 100 }, protein = 5 },
                },
            },
        })));

    private static FakeHttpHandler Source(IEnumerable<string> pages) =>
        new FakeHttpHandler()
            .On("/oauth2/token", _ => FakeHttpHandler.Json(
                """{"access_token":"token","refresh_token":"refresh","expires_in":7200,"user_id":"u1"}"""))
            .On(Diary, [.. pages.Select(page => (Func<HttpRequestMessage, HttpResponseMessage>)(_ => FakeHttpHandler.Json(page)))]);

    private static string Page(IReadOnlyList<MyFitnessPalDiaryEntry> entries, string? cursor, bool hasPrevious) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                batchSync = new
                {
                    foodDiaryEntries = new
                    {
                        edges = entries.Select(e => new
                        {
                            node = e.Deleted
                                ? (object)new { __typename = "DeletedFoodDiaryEntry", id = e.Id }
                                : new
                                {
                                    __typename = "ActiveFoodDiaryEntry",
                                    id = e.Id,
                                    date = e.Date,
                                    consumedAt = e.ConsumedAt,
                                    quantity = 1,
                                    consumedNutrientSet = new { calories = 100, protein = 5, totalCarbohydrates = e.Carbs ? 30 : (int?)null },
                                },
                            syncEdgeInfo = e.SyncInfo
                                ? new { operation = e.Deleted ? "DELETE" : "UPSERT", lastModifiedAt = e.LastModifiedAt }
                                : null,
                        }),
                        pageInfo = new { hasPreviousPage = hasPrevious, startCursor = cursor },
                    },
                },
            },
        });
}
