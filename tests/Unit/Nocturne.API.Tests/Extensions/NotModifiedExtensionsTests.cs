using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Extensions;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Extensions;

/// <summary>The one reading of <c>If-Modified-Since</c>, and its comparison with the time of a write.</summary>
[Trait("Category", "Unit")]
public class NotModifiedExtensionsTests
{
    private sealed class Reads : ControllerBase;

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 5, 400, TimeSpan.Zero);

    /// <summary>A read of an API configured with <paramref name="marginMs"/>, or with no margin registered.</summary>
    private static Reads Conditional(string? ifModifiedSince, int? marginMs = 0)
    {
        var services = new ServiceCollection();
        if (marginMs is { } ms)
            services.AddSingleton(new HistoryCommitMargin(TimeSpan.FromMilliseconds(ms)));
        var controller = new Reads
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() },
            },
        };
        if (ifModifiedSince is not null)
            controller.Request.Headers.IfModifiedSince = ifModifiedSince;
        return controller;
    }

    [Theory]
    [InlineData("Tue, 01 Dec 2026 12:00:02 GMT", false)]
    [InlineData("Tue, 01 Dec 2026 12:00:03 GMT", true)]
    [InlineData("Tue, 01 Dec 2026 12:00:04 GMT", true)]
    [InlineData("2026-12-01T12:00:03", true)]
    [InlineData("2026-12-01T12:00:02.999", false)]
    [InlineData("yesterday", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_write_is_compared_to_the_second_and_a_header_that_does_not_parse_is_ignored(string? header, bool notModified)
    {
        var controller = Conditional(header);

        var result = controller.NotModifiedSinceWrite(Now.AddSeconds(-2).AddMilliseconds(500), new FakeTimeProvider(Now));

        (result?.StatusCode).Should().Be(notModified ? 304 : null);
        controller.Response.Headers.LastModified.ToString().Should().Be("Tue, 01 Dec 2026 12:00:03 GMT");
    }

    [Theory]
    [InlineData(-400, false)]
    [InlineData(0, false)]
    [InlineData(3000, false)]
    [InlineData(-401, true)]
    public void Nothing_is_sent_or_answered_until_the_second_of_the_write_is_over(int writtenMs, bool sent)
    {
        var controller = Conditional("Tue, 01 Dec 2026 13:00:00 GMT");

        var result = controller.NotModifiedSinceWrite(Now.AddMilliseconds(writtenMs), new FakeTimeProvider(Now));

        (result?.StatusCode).Should().Be(sent ? 304 : null);
        (controller.Response.Headers.LastModified.Count > 0).Should().Be(sent);
    }

    [Theory]
    [InlineData(null, 2999, false)]
    [InlineData(null, 3000, true)]
    [InlineData(null, 3001, true)]
    [InlineData(500, 1499, false)]
    [InlineData(500, 1500, true)]
    public void Nothing_is_sent_or_answered_until_a_write_of_that_second_has_had_the_margin_to_commit(
        int? marginMs, int readMs, bool sent)
    {
        var second = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var controller = Conditional("Tue, 01 Dec 2026 13:00:00 GMT", marginMs);

        var result = controller.NotModifiedSinceWrite(
            second.AddMilliseconds(100), new FakeTimeProvider(second.AddMilliseconds(readMs)));

        (result?.StatusCode).Should().Be(sent ? 304 : null);
        controller.Response.Headers.LastModified.ToString().Should().Be(sent ? "Tue, 01 Dec 2026 12:00:00 GMT" : "");
    }

    [Theory]
    [InlineData(-60_000, "Tue, 01 Dec 2026 13:00:00 GMT", 304)]
    [InlineData(-60_000, null, null)]
    [InlineData(0, null, null)]
    [InlineData(null, "Tue, 01 Dec 2026 13:00:00 GMT", null)]
    public void Every_answer_makes_a_cache_ask_again(int? writtenMs, string? header, int? status)
    {
        var controller = Conditional(header);

        var result = controller.NotModifiedSinceWrite(
            writtenMs is { } ms ? Now.AddMilliseconds(ms) : null, new FakeTimeProvider(Now));

        (result?.StatusCode).Should().Be(status);
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-cache");
    }

    [Theory]
    [InlineData("2026-12-01T12:00:03", "2026-12-01T12:00:03Z")]
    [InlineData("2026-12-01T12:00:03+02:00", "2026-12-01T10:00:03Z")]
    public void A_header_that_names_no_zone_is_utc(string header, string instant) =>
        Conditional(header).Request.IfModifiedSince().Should().Be(DateTimeOffset.Parse(instant));
}
