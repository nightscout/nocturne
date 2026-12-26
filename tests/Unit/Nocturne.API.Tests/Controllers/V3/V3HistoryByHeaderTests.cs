using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// <c>GET /api/v3/{collection}/history</c> reads its cursor from the <c>Last-Modified</c> request header, as
/// Nightscout 15.0.9 does: from the start of the second the header names.
/// </summary>
[Trait("Category", "Unit")]
public class V3HistoryByHeaderTests
{
    private const long Second = 1_766_000_000_000;

    private readonly Mock<IProfileProjectionService> _profiles = new();
    private (long Since, int Limit)? _read;

    [Theory]
    [InlineData("Wed, 17 Dec 2025 19:33:20 GMT")]
    [InlineData("2025-12-17T19:33:20Z")]
    [InlineData("2025-12-17T19:33:20.750Z")]
    [InlineData("2025-12-17T21:33:20+02:00")]
    [InlineData("1766000000")]
    [InlineData("1766000000000")]
    [InlineData("1766000000999")]
    public async Task TheReadStartsAtTheSecondOfTheHeader(string header)
    {
        var controller = Controller(header);

        (await controller.GetProfileHistorySinceHeader()).Should().BeOfType<OkObjectResult>();

        _read.Should().Be((Second - 1, 1000));
        controller.Response.Headers.ETag.ToString().Should().Be($"W/\"{Second}\"", "a client that polls must not go back in time");
        controller.Response.Headers.LastModified.ToString().Should().Be("Wed, 17 Dec 2025 19:33:20 GMT");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yesterday")]
    [InlineData("Fri, 31 Dec 1999 23:59:59 GMT")]
    public async Task AHeaderThatGivesNoTimeIsRefused(string? header)
    {
        var answer = (await Controller(header).GetProfileHistorySinceHeader()).Should().BeOfType<ObjectResult>().Subject;

        answer.StatusCode.Should().Be(400);
        JsonSerializer.SerializeToElement(answer.Value).GetProperty("message").GetString()
            .Should().Be("Bad or missing Last-Modified header/parameter");
        _read.Should().BeNull();
    }

    [Fact]
    public async Task ATimeInThePathWinsOverTheHeaderAndIsReadAfter()
    {
        await Controller("Wed, 17 Dec 2025 19:33:20 GMT").GetProfileHistory(5_000);

        _read.Should().Be((5_000L, 1000));
    }

    [Theory]
    [InlineData(150, 150)]
    [InlineData(5000, 1000)]
    [InlineData(0, 1)]
    public async Task ProfileHistoryHoldsUpToAThousandProfiles(int limit, int read)
    {
        await Controller(null).GetProfileHistory(5_000, limit);

        _read.Should().Be((5_000L, read));
    }

    private ProfileController Controller(string? header)
    {
        _profiles
            .Setup(s => s.GetProfilesModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((long since, int limit, CancellationToken _) => _read = (since, limit))
            .ReturnsAsync(new ModifiedSincePage<Profile>([], null));
        var context = new DefaultHttpContext();
        if (header is not null)
            context.Request.Headers.LastModified = header;
        return new ProfileController(
            _profiles.Object, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>())
        {
            ControllerContext = new() { HttpContext = context },
        };
    }
}
