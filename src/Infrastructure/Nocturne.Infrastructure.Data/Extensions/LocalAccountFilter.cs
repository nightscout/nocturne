using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// "An account of this server" in a query: <see cref="AccountOfThisServer.Is"/> is mapped to SQL, so a
/// query names the same method a loaded row is read by, and <c>LocalAccountFilterPostgresTests</c>
/// pins the two equal.
/// </summary>
public static class LocalAccountFilter
{
    /// <summary>Drops every account of another server.</summary>
    public static IQueryable<SubjectEntity> OfThisServer(this IQueryable<SubjectEntity> subjects) =>
        subjects.Where(s => AccountOfThisServer.Is(s.Kind));

    internal static void Register(ModelBuilder modelBuilder) =>
        modelBuilder.HasDbFunction(typeof(AccountOfThisServer).GetMethod(nameof(AccountOfThisServer.Is), [typeof(SubjectKind)])!)
            .HasTranslation(args => new SqlBinaryExpression(
                ExpressionType.Equal,
                args[0],
                new SqlConstantExpression(SubjectKind.Local, typeof(SubjectKind), args[0].TypeMapping),
                typeof(bool),
                typeMapping: null));
}
