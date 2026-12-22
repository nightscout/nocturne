using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests.Extensions;

/// <summary>The one reading of <c>If-Modified-Since</c>, and its comparison with the time of a write.</summary>
[Trait("Category", "Unit")]
public class NotModifiedExtensionsTests
{
    private sealed class Reads : ControllerBase;

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 5, 400, TimeSpan.Zero);

    private static Reads Conditional(string? ifModifiedSince)
    {
        var controller = new Reads { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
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
    [InlineData("2026-12-01T12:00:03", "2026-12-01T12:00:03Z")]
    [InlineData("2026-12-01T12:00:03+02:00", "2026-12-01T10:00:03Z")]
    public void A_header_that_names_no_zone_is_utc(string header, string instant) =>
        Conditional(header).Request.IfModifiedSince().Should().Be(DateTimeOffset.Parse(instant));
}
