using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// Applies <see cref="ShareFields"/> to each row a context reads while its reader is a share, before anything sees it.
/// </summary>
/// <remarks>
/// Every context has it and asks for its reader at each row, so one that was used before the request was known to be a
/// share withholds from then on, as Row Level Security narrows it from its next connection. An
/// <c>IMaterializationInterceptor</c> cannot do that: EF Core fixes the interceptors at the first use of a context, and
/// with one on every context it allocates for every row, which makes a long read many times slower. A row that a context
/// tracks already does not come by here again, so <see cref="Interceptors.TenantConnectionInterceptor"/> refuses a share
/// a context that tracks one from before.
/// </remarks>
#pragma warning disable EF1001 // Internal API. CreateMaterializeExpression is not virtual, and EF Core calls it through the interface.
internal sealed class ShareFieldMaterializerSource(StructuralTypeMaterializerSourceDependencies dependencies)
    : RelationalStructuralTypeMaterializerSource(dependencies), IStructuralTypeMaterializerSource
{
    private static readonly MethodInfo ServedMethod =
        typeof(ShareFieldMaterializerSource).GetMethod(nameof(Served), BindingFlags.NonPublic | BindingFlags.Static)!;

    public new Expression CreateMaterializeExpression(
        StructuralTypeMaterializerSourceParameters parameters, Expression materializationContextExpression)
    {
        var row = base.CreateMaterializeExpression(parameters, materializationContextExpression);
        return parameters.StructuralType is IEntityType
            ? Expression.Call(
                ServedMethod.MakeGenericMethod(row.Type),
                row,
                Expression.Property(materializationContextExpression, nameof(MaterializationContext.Context)))
            : row;
    }

    private static T Served<T>(T row, DbContext context)
        where T : class
    {
        if (context is NocturneDbContext { IsShareContext: true })
            ShareFields.Withhold(row);
        return row;
    }
}
#pragma warning restore EF1001
