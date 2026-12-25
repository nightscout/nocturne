using Microsoft.AspNetCore.SignalR;
using Microsoft.CodeAnalysis;
using Nocturne.API.Hubs;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Only <see cref="HubEventExtensions"/> hands SignalR a method name, so no event is sent under a name
/// that <see cref="Core.Models.HubEvent"/>, and with it every generated client, lacks.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HubEventSenderGuardTests
{
    private const string Sender = "src/API/Nocturne.API/Hubs/HubEventExtensions.cs";

    private static readonly string[] Names =
    [
        nameof(IClientProxy.SendCoreAsync), nameof(ISingleClientProxy.InvokeCoreAsync),
        nameof(ClientProxyExtensions.SendAsync), nameof(ClientProxyExtensions.InvokeAsync),
    ];

    private static bool SendsToHubClients(ISymbol symbol) =>
        symbol.IsMemberOrImplementation(typeof(IClientProxy).FullName!, nameof(IClientProxy.SendCoreAsync))
        || symbol.IsMemberOrImplementation(typeof(ISingleClientProxy).FullName!, nameof(ISingleClientProxy.InvokeCoreAsync))
        || symbol.IsMember(typeof(ClientProxyExtensions).FullName!, nameof(ClientProxyExtensions.SendAsync))
        || symbol.IsMember(typeof(ClientProxyExtensions).FullName!, nameof(ClientProxyExtensions.InvokeAsync));

    [Fact]
    public void Only_the_hub_event_extension_sends_by_name()
    {
        var compilation = RepoCompilation.Under("src");
        var uses = RepoSources.Src
            .Where(file => file.Path.StartsWith("src/API/", StringComparison.Ordinal))
            .Select(file => compilation.MembersUsing(file, Names, SendsToHubClients))
            .ToList();

        uses.SelectMany(use => use.Unbound).Should().BeEmpty("a send the scan cannot bind may be a hub's");
        uses.SelectMany(use => use.Members).Should().Equal(
            $"{Sender}: {nameof(HubEventExtensions)}.{nameof(HubEventExtensions.SendEventAsync)}");
    }
}
