using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Hubs;

namespace Nocturne.API.Tests.Hubs;

/// <summary>The hubs of the API assembly and the methods a client can invoke on them.</summary>
internal static class HubReflection
{
    /// <summary>
    /// Every concrete <see cref="Hub"/>, not only <see cref="TenantAwareHub"/> descendants: the filter is
    /// added to <c>HubOptions</c> globally, so it gates every hub in the assembly and a scan has to cover
    /// the same set or a hub outside that hierarchy is guarded but unexamined.
    /// </summary>
    public static IEnumerable<Type> Hubs() =>
        typeof(DataHub).Assembly.GetTypes().Where(t => t.IsAssignableTo(typeof(Hub)) && !t.IsAbstract);

    /// <summary>
    /// Every method a client can invoke on a hub: declared on the hub itself and not an override of a
    /// <see cref="Hub"/> lifetime member.
    /// </summary>
    /// <remarks>
    /// The lifetime overrides (<c>OnConnectedAsync</c>, <c>OnDisconnectedAsync</c>) are excluded because
    /// <see cref="IHubFilter.InvokeMethodAsync"/> never sees them: SignalR routes them through
    /// <see cref="IHubFilter.OnConnectedAsync"/> and <see cref="IHubFilter.OnDisconnectedAsync"/> instead,
    /// so an attribute declared on one would be inert.
    /// </remarks>
    public static IEnumerable<MethodInfo> Methods() =>
        Hubs()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetBaseDefinition().DeclaringType == m.DeclaringType);
}
