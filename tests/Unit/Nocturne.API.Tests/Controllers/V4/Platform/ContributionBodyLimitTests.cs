using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.Core.Models.Content;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

/// <summary>How large the body of a contribution may be, next to the largest one that passes validation or is really sent.</summary>
[Trait("Category", "Unit")]
public class ContributionBodyLimitTests
{
    private static long LimitOf(Type controller, string action) =>
        controller.GetMethod(action)!.GetCustomAttributes()
            .OfType<IRequestSizeLimitMetadata>().Single().MaxRequestBodySize!.Value;

    [Theory]
    [InlineData(nameof(ContentContributionsController.SubmitContribution))]
    [InlineData(nameof(ContentContributionsController.AcceptRelayedContribution))]
    public void A_page_of_the_largest_size_fits_in_its_longest_spelling(string action)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { content = new string('<', ContentContributionsController.MaxContentBytes) });

        LimitOf(typeof(ContentContributionsController), action).Should().BeInRange(body.Length, body.Length + 128 * 1024);
    }

    [Theory]
    [InlineData(nameof(TranslationsController.SubmitContribution), TranslationsController.MaxEntries, 16)]
    [InlineData(nameof(TranslationsController.UpsertDrafts), TranslationsController.MaxEntries, 16)]
    [InlineData(nameof(TranslationsController.AcceptRelayedContribution), TranslationsController.MaxRelayEntries, 4)]
    public void As_many_entries_as_are_accepted_fit(string action, int entries, int megabytes)
    {
        // Each longer than nine in ten messages of the catalogs, in a script whose every letter is escaped.
        var body = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Repeat(
            new { msgId = new string('m', 200), translation = new string('\u0436', 200) }, entries));

        LimitOf(typeof(TranslationsController), action).Should().Be(megabytes * 1024 * 1024).And.BeGreaterThan(body.Length);
    }
}
