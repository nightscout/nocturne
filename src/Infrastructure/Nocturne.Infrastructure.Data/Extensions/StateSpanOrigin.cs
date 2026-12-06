using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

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

    /// <summary><see cref="NotWrittenFromTreatment"/> as SQL over <c>state_spans</c> aliased <c>s</c>, taking the marker JSON as <paramref name="markerParameter"/>.</summary>
    internal static string NotWrittenFromTreatmentSql(int markerParameter) =>
        $"NOT (s.original_id IS NOT NULL AND s.metadata IS NOT NULL AND s.metadata @> {{{markerParameter}}}::jsonb)";
}
