using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

public class AlertCustomSoundLimitTests
{
    [Theory]
    [InlineData(1, StatusCodes.Status201Created)]
    [InlineData(0, StatusCodes.Status400BadRequest)]
    public async Task A_site_keeps_sounds_up_to_the_limit(int free, int expected)
    {
        var tenant = Guid.CreateVersion7();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options) { TenantId = tenant };
        db.AlertCustomSounds.AddRange(Enumerable.Range(0, AlertCustomSoundsController.MaxSounds - free)
            .Select(i => new AlertCustomSoundEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, Name = $"{i}.mp3", MimeType = "audio/mpeg", Data = [1], FileSize = 1,
            }));
        await db.SaveChangesAsync();
        var controller = new AlertCustomSoundsController(
            new TestNocturneDbContextFactory(db), NullLogger<AlertCustomSoundsController>.Instance, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        byte[] audio = [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0];

        var result = await controller.UploadSound(
            new FormFile(new MemoryStream(audio), 0, audio.Length, "file", "new.mp3"), CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(expected);
    }
}
