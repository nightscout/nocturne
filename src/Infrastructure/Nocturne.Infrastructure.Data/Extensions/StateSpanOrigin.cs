using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Tells a state span the treatment decomposer wrote from a legacy treatment from one a connector or
/// the activity upload wrote, where both share a category (<see cref="StateSpanCategory.Exercise"/>).
/// </summary>
public static class StateSpanOrigin
{
    /// <summary>
    /// The spans written from a treatment: under a record id, with the treatments collection marker
    /// (<see cref="StateSpanMetadataExtensions.TreatmentsCollectionJson"/>).
    /// </summary>
    public static readonly Expression<Func<StateSpanEntity, bool>> WrittenFromTreatment =
        s => s.LegacyId != null
            && s.MetadataJson != null
            && EF.Functions.JsonContains(s.MetadataJson!, StateSpanMetadataExtensions.TreatmentsCollectionJson);

    /// <summary>The spans <see cref="WrittenFromTreatment"/> does not match.</summary>
    public static readonly Expression<Func<StateSpanEntity, bool>> NotWrittenFromTreatment =
        Expression.Lambda<Func<StateSpanEntity, bool>>(
            Expression.Not(WrittenFromTreatment.Body), WrittenFromTreatment.Parameters);

    /// <summary>The names of <see cref="ActivityStateSpanMapper.ActivityCategories"/>.</summary>
    internal static readonly List<string> ActivityCategories =
        [.. ActivityStateSpanMapper.ActivityCategories.Select(c => c.ToString())];

    private static readonly Expression<Func<StateSpanEntity, bool>> InActivityCategory =
        s => ActivityCategories.Contains(s.Category);

    /// <summary>
    /// The spans an activity wrote: of an activity category (<see cref="ActivityStateSpanMapper.ActivityCategories"/>),
    /// and not <see cref="WrittenFromTreatment"/>. Every other span of a category a treatment writes is the treatment's.
    /// </summary>
    public static readonly Expression<Func<StateSpanEntity, bool>> WrittenFromActivity =
        Expression.Lambda<Func<StateSpanEntity, bool>>(
            Expression.AndAlso(
                ReplacingExpressionVisitor.Replace(
                    InActivityCategory.Parameters[0], NotWrittenFromTreatment.Parameters[0], InActivityCategory.Body),
                NotWrittenFromTreatment.Body),
            NotWrittenFromTreatment.Parameters);

    /// <summary>The spans <see cref="WrittenFromActivity"/> does not match.</summary>
    public static readonly Expression<Func<StateSpanEntity, bool>> NotWrittenFromActivity =
        Expression.Lambda<Func<StateSpanEntity, bool>>(
            Expression.Not(WrittenFromActivity.Body), WrittenFromActivity.Parameters);

    /// <summary><see cref="NotWrittenFromTreatment"/> as SQL over <c>state_spans</c> aliased <c>s</c>, taking the marker JSON as <paramref name="markerParameter"/>.</summary>
    internal static string NotWrittenFromTreatmentSql(int markerParameter) =>
        $"NOT (s.original_id IS NOT NULL AND s.metadata IS NOT NULL AND s.metadata @> {{{markerParameter}}}::jsonb)";
}
