using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Repository for compression low suggestion operations
/// </summary>
public class CompressionLowRepository : ICompressionLowRepository
{
    private readonly INocturneDbContextFactory _contexts;

    /// <inheritdoc cref="ICompressionLowRepository" />
    public CompressionLowRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <summary>
    /// Get suggestions with optional filtering
    /// </summary>
    /// <param name="status">Optional status filter.</param>
    /// <param name="nightOf">Optional night filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of compression low suggestions.</returns>
    public async Task<IEnumerable<CompressionLowSuggestion>> GetSuggestionsAsync(
        CompressionLowStatus? status = null,
        DateOnly? nightOf = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.CompressionLowSuggestions.AsQueryable();

        if (status.HasValue)
            query = query.Where(s => s.Status == status.Value.ToString());

        if (nightOf.HasValue)
            query = query.Where(s => s.NightOf == nightOf.Value);

        var lows = await query
            .OrderByDescending(s => s.NightOf)
            .ThenByDescending(s => s.StartMills)
            .WithLowestSide(db)
            .ToListAsync(cancellationToken);

        return lows.Select(ToDomainModel);
    }

    /// <summary>
    /// Get a specific suggestion by ID
    /// </summary>
    /// <param name="id">The unique identifier of the suggestion.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The suggestion, or null if not found.</returns>
    public async Task<CompressionLowSuggestion?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var low = await db.CompressionLowSuggestions
            .Where(s => s.Id == id)
            .WithLowestSide(db)
            .FirstOrDefaultAsync(cancellationToken);

        return low != null ? ToDomainModel(low) : null;
    }

    private static CompressionLowSuggestion ToDomainModel(CompressionLowRead low)
    {
        var model = CompressionLowMapper.ToDomainModel(low.Suggestion);
        model.LowestOutsideSensorRange = low.LowestOutsideSensorRange;
        return model;
    }

    /// <summary>
    /// Create a new suggestion
    /// </summary>
    /// <param name="suggestion">The suggestion to create.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created suggestion.</returns>
    public async Task<CompressionLowSuggestion> CreateAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = CompressionLowMapper.ToEntity(suggestion);
        db.CompressionLowSuggestions.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return CompressionLowMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task CreateManyAsync(
        IReadOnlyCollection<CompressionLowSuggestion> suggestions,
        CancellationToken cancellationToken = default)
    {
        if (suggestions.Count == 0)
            return;

        await using var db = await _contexts.CreateAsync(cancellationToken);
        db.CompressionLowSuggestions.AddRange(suggestions.Select(CompressionLowMapper.ToEntity));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryReviewAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await StoreReviewAsync(
            db.CompressionLowSuggestions.Where(s => s.Status == "Pending"), suggestion, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAcceptanceAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await StoreReviewAsync(
            db.CompressionLowSuggestions.Where(s => s.Status == "Accepted" && s.StateSpanId == null),
            suggestion, cancellationToken);
    }

    private static async Task<bool> StoreReviewAsync(
        IQueryable<CompressionLowSuggestionEntity> reviewable,
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken)
    {
        var status = suggestion.Status.ToString();
        return await reviewable
            .Where(s => s.Id == suggestion.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Status, status)
                .SetProperty(s => s.ReviewedAt, suggestion.ReviewedAt)
                .SetProperty(s => s.StateSpanId, suggestion.StateSpanId), cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task SetDataSourceAsync(Guid id, string dataSource, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        await db.CompressionLowSuggestions
            .Where(s => s.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DataSource, dataSource), cancellationToken);
    }

    /// <summary>
    /// Count pending suggestions for a night
    /// </summary>
    /// <param name="nightOf">The night to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count of pending suggestions.</returns>
    public async Task<int> CountPendingForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.CompressionLowSuggestions
            .CountAsync(s => s.NightOf == nightOf && s.Status == "Pending", cancellationToken);
    }

    /// <summary>
    /// Check if active (Pending or Accepted) suggestions exist for a night.
    /// Dismissed suggestions do not block re-detection.
    /// </summary>
    /// <param name="nightOf">The night to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if active suggestions exist, otherwise false.</returns>
    public async Task<bool> ActiveSuggestionsExistForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.CompressionLowSuggestions
            .AnyAsync(s => s.NightOf == nightOf
                && (s.Status == "Pending" || s.Status == "Accepted"),
                cancellationToken);
    }

    /// <summary>
    /// Check if a suggestion of any status exists for a night.
    /// </summary>
    /// <param name="nightOf">The night to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if any suggestion exists, otherwise false.</returns>
    public async Task<bool> AnySuggestionExistsForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.CompressionLowSuggestions
            .AnyAsync(s => s.NightOf == nightOf, cancellationToken);
    }

    /// <summary>
    /// Delete a suggestion by ID
    /// </summary>
    /// <param name="id">The unique identifier of the suggestion to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the suggestion was deleted, otherwise false.</returns>
    public async Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.CompressionLowSuggestions
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity == null)
            return false;

        db.CompressionLowSuggestions.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
