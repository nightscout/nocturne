using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Helpers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Custom sounds that alerts can play. Upload, list, stream and delete sound files.
/// </summary>
/// <remarks>
/// Uploading and deleting require <see cref="Scope.AlertsReadWrite"/>: the stored audio is
/// what an alert plays, and an upload writes tenant-scoped caller-supplied bytes. The class-level
/// <c>[Authorize]</c> alone is satisfied by read-only credentials such as a guest-link session,
/// which holds <c>alerts.read</c>.
/// </remarks>
/// <seealso cref="NocturneDbContext"/>
[ApiController]
[System.ComponentModel.DisplayName("Alert Sounds")]
[Tags("Monitoring")]
[Authorize]
[Route("api/v4/alert-sounds")]
[DenyNoAccountViewer]
public class AlertCustomSoundsController : ControllerBase
{
    /// <summary>The most sounds a site keeps.</summary>
    internal const int MaxSounds = 100;

    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ILogger<AlertCustomSoundsController> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="AlertCustomSoundsController"/>.
    /// </summary>
    public AlertCustomSoundsController(
        INocturneDbContextFactory contextFactory,
        ILogger<AlertCustomSoundsController> logger,
        TimeProvider time)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Upload a custom alert sound file.
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.AlertsReadWrite)]
    [RequestSizeLimit(512_000)]
    [ProducesResponseType(typeof(AlertCustomSoundResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AlertCustomSoundResponse>> UploadSound(
        [FromForm] IFormFile file, CancellationToken ct)
    {
        if (file.Length > 512_000)
            return this.BadRequestProblem("File exceeds 500KB limit");

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var data = ms.ToArray();

        if (AudioFormat.Detect(data) is not { } mimeType)
            return this.BadRequestProblem("File must be MP3, WAV, Ogg, FLAC, WebM, M4A or AAC audio");

        await using var db = await _contextFactory.CreateAsync(ct);

        if (await db.AlertCustomSounds.CountAsync(ct) >= MaxSounds)
            return this.BadRequestProblem($"A site keeps at most {MaxSounds} sounds. Delete one first.");

        var entity = new AlertCustomSoundEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            Name = SoundName(file.FileName),
            MimeType = mimeType,
            Data = data,
            FileSize = data.Length,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        };

        db.AlertCustomSounds.Add(entity);
        await db.SaveChangesAsync(ct);

        var response = new AlertCustomSoundResponse
        {
            Id = entity.Id,
            Name = entity.Name,
            MimeType = entity.MimeType,
            FileSize = entity.FileSize,
            CreatedAt = entity.CreatedAt,
        };

        return StatusCode(StatusCodes.Status201Created, response);
    }

    /// <summary>The file name as the column can hold it: cut at its length, with the extension kept.</summary>
    internal static string SoundName(string fileName)
    {
        var name = fileName.Replace("\0", "");
        if (name.Length <= AlertCustomSoundEntity.MaxNameLength)
            return name;

        var extension = Path.GetExtension(name);
        if (extension.Length > 8)
            extension = "";
        var stem = name[..(AlertCustomSoundEntity.MaxNameLength - extension.Length)];
        return (char.IsHighSurrogate(stem[^1]) ? stem[..^1] : stem) + extension;
    }

    /// <summary>
    /// List all custom sounds for the current tenant (metadata only, no audio data).
    /// </summary>
    [HttpGet]
    [RequireScope(Scope.AlertsRead)]
    [ProducesResponseType(typeof(List<AlertCustomSoundResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<AlertCustomSoundResponse>>> GetSounds(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        var sounds = await db.AlertCustomSounds
            .AsNoTracking()
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new AlertCustomSoundResponse
            {
                Id = s.Id,
                Name = s.Name,
                MimeType = s.MimeType,
                FileSize = s.FileSize,
                CreatedAt = s.CreatedAt,
            })
            .ToListAsync(ct);

        return Ok(sounds);
    }

    /// <summary>
    /// Stream the raw audio bytes for a custom sound.
    /// </summary>
    [HttpGet("{id:guid}/stream")]
    [RequireScope(Scope.AlertsRead)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> StreamSound(Guid id, CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        var entity = await db.AlertCustomSounds
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, ct);

        if (entity is null)
            return NotFound();

        Response.Headers.CacheControl = "private, max-age=86400";
        return File(entity.Data, AudioFormat.Detect(entity.Data) ?? "application/octet-stream");
    }

    /// <summary>
    /// Delete a custom sound.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteSound(Guid id, CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        var entity = await db.AlertCustomSounds
            .FirstOrDefaultAsync(s => s.Id == id, ct);

        if (entity is null)
            return NotFound();

        db.AlertCustomSounds.Remove(entity);
        await db.SaveChangesAsync(ct);

        return NoContent();
    }
}

#region DTOs

public class AlertCustomSoundResponse
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public int FileSize { get; set; }
    public DateTime CreatedAt { get; set; }
}

#endregion
