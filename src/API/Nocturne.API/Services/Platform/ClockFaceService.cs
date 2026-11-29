using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// Domain service for managing clock face configurations. Persists <see cref="ClockFace"/> entities
/// with their layout as JSON, supporting create, read, update, delete, and listing
/// operations for the clock face editor. Nothing it logs names a face: the id is the face's public link.
/// </summary>
/// <seealso cref="IClockFaceService"/>
public class ClockFaceService : IClockFaceService
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ISubjectRepository _subjects;
    private readonly TimeProvider _time;
    private readonly ILogger<ClockFaceService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public ClockFaceService(
        INocturneDbContextFactory contexts,
        ISubjectRepository subjects,
        TimeProvider timeProvider,
        ILogger<ClockFaceService> logger)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ClockFace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.ClockFaces
            .AsNoTracking()
            .FirstOrDefaultAsync(cf => cf.Id == id, cancellationToken);

        return entity is null ? null : MapToModel(entity);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One conditional statement, never a tracked save: a save would stamp <c>updated_at</c> and write
    /// a mutation audit row on every heartbeat. The face's times as <see cref="GetByIdAsync"/> read them
    /// skip the statement when <see cref="ClockScreenStatus.HeartbeatDue"/> says nothing would change,
    /// and its WHERE repeats the test against the row, so a poll that raced another matches nothing.
    /// </remarks>
    public async Task RecordHeartbeatAsync(ClockFace face, bool visible, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (!ClockScreenStatus.HeartbeatDue(face.LastSeenAt, face.LastVisibleAt, visible, now))
        {
            return;
        }

        var id = face.Id;
        var stale = now - ClockScreenStatus.HeartbeatInterval;
        var settled = now - ClockScreenStatus.StateChangeFloor;
        try
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            if (visible)
            {
                await db.ClockFaces
                    .Where(cf => cf.Id == id
                        && (cf.LastSeenAt == null
                            || (cf.LastVisibleAt != null && cf.LastVisibleAt >= cf.LastSeenAt && cf.LastVisibleAt < stale)
                            || ((cf.LastVisibleAt == null || cf.LastVisibleAt < cf.LastSeenAt) && cf.LastSeenAt <= settled)))
                    .ExecuteUpdateAsync(
                        set => set.SetProperty(cf => cf.LastSeenAt, now).SetProperty(cf => cf.LastVisibleAt, now),
                        cancellationToken);
            }
            else
            {
                await db.ClockFaces
                    .Where(cf => cf.Id == id
                        && (cf.LastSeenAt == null
                            || ((cf.LastVisibleAt == null || cf.LastVisibleAt < cf.LastSeenAt) && cf.LastSeenAt < stale)
                            || (cf.LastVisibleAt != null && cf.LastVisibleAt >= cf.LastSeenAt && cf.LastVisibleAt <= settled)))
                    .ExecuteUpdateAsync(set => set.SetProperty(cf => cf.LastSeenAt, now), cancellationToken);
            }
        }
        catch (DbException ex)
        {
            LogHeartbeatFailed(ex);
        }
        catch (RetryLimitExceededException ex)
        {
            LogHeartbeatFailed(ex);
        }
        catch (InvalidOperationException ex)
        {
            LogHeartbeatFailed(ex);
        }
    }

    /// <remarks>EF wraps a transient failure in <see cref="InvalidOperationException"/> when the context has no retrying strategy.</remarks>
    private void LogHeartbeatFailed(Exception ex) =>
        _logger.LogWarning(ex, "Could not record a clock face heartbeat");

    /// <inheritdoc />
    public async Task<IEnumerable<ClockFaceListItem>> GetByUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var rows = await db.ClockFaces
            .AsNoTracking()
            .Where(cf => cf.UserId == userId)
            .OrderByDescending(cf => cf.UpdatedAt ?? cf.CreatedAt)
            .Select(cf => new { cf.Id, cf.Name, cf.CreatedAt, cf.UpdatedAt, cf.LastSeenAt, cf.LastVisibleAt })
            .ToListAsync(cancellationToken);

        var now = _time.GetUtcNow().UtcDateTime;
        return rows.Select(cf => new ClockFaceListItem
        {
            Id = cf.Id,
            Name = cf.Name,
            CreatedAt = cf.CreatedAt,
            UpdatedAt = cf.UpdatedAt,
            Screen = ClockScreenStatus.At(cf.LastSeenAt, cf.LastVisibleAt, now),
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<ClockFaceConfig> GetStarterConfigAsync(string userId, CancellationToken cancellationToken = default)
    {
        var preferences = Guid.TryParse(userId, out var subjectId)
            ? (await _subjects.GetAsync(subjectId, cancellationToken))?.Preferences
            : null;

        return ClockFaceConfig.Starter(UserDisplayPreferences.Deserialize(preferences));
    }

    /// <inheritdoc />
    public async Task<ClockFace> CreateAsync(string userId, CreateClockFaceRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var config = request.Config ?? await GetStarterConfigAsync(userId, cancellationToken);
        var entity = new ClockFaceEntity
        {
            UserId = userId,
            Name = request.Name,
            ConfigJson = Serialize(config),
        };

        db.ClockFaces.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created a clock face for user {UserId}", userId);
        return MapToModel(entity);
    }

    /// <inheritdoc />
    public async Task<ClockFace?> UpdateAsync(Guid id, string userId, UpdateClockFaceRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.ClockFaces
            .FirstOrDefaultAsync(cf => cf.Id == id && cf.UserId == userId, cancellationToken);

        if (entity is null)
            return null;

        if (request.Name != null)
            entity.Name = request.Name;

        if (request.Config != null)
            entity.ConfigJson = Serialize(request.Config);

        entity.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated a clock face for user {UserId}", userId);
        return MapToModel(entity);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, string userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.ClockFaces
            .FirstOrDefaultAsync(cf => cf.Id == id && cf.UserId == userId, cancellationToken);

        if (entity is null)
            return false;

        db.ClockFaces.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted a clock face for user {UserId}", userId);
        return true;
    }

    /// <summary>The <c>clock_faces.config</c> storage form, shared with the sample-data seeder.</summary>
    public static string Serialize(ClockFaceConfig config) => JsonSerializer.Serialize(config, JsonOptions);

    private static ClockFace MapToModel(ClockFaceEntity entity)
    {
        var config = string.IsNullOrEmpty(entity.ConfigJson)
            ? new ClockFaceConfig()
            : JsonSerializer.Deserialize<ClockFaceConfig>(entity.ConfigJson, JsonOptions) ?? new ClockFaceConfig();

        return new ClockFace
        {
            Id = entity.Id,
            UserId = entity.UserId,
            Name = entity.Name,
            Config = config,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            LastSeenAt = entity.LastSeenAt,
            LastVisibleAt = entity.LastVisibleAt,
        };
    }
}
