using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>Applies <see cref="ShareFields"/> to each row a context of a share reads, before anything sees it.</summary>
public sealed class ShareFieldInterceptor : IMaterializationInterceptor
{
    /// <summary>The one instance: EF builds a service provider of its own for each.</summary>
    public static readonly ShareFieldInterceptor Instance = new();

    private ShareFieldInterceptor()
    {
    }

    /// <inheritdoc />
    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (materializationData.Context is NocturneDbContext { IsShareContext: true })
            ShareFields.Withhold(entity);
        return entity;
    }
}
